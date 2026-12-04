using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace StreamFin;

// One song as a playlist from elsewhere describes it. Only what is needed to find the same recording here.
// Video is a YouTube video's whole title and channel, kept for a last search when the title does not split cleanly.
public sealed record ImportTrack(string Title, string Artist, string? Album, int? DurationMs, string? Isrc, string? Video = null);

// A playlist read from somewhere: its name, its songs, and how to read it again (null when it cannot be, such as pasted
// text). Missing counts songs the source has but could not hand over (Spotify's embed stops at 100). Origin names where
// a list without a source came from, such as an export file.
public sealed record ImportList(string Name, IReadOnlyList<ImportTrack> Tracks, string? Source, int Missing = 0, string? Note = null, string? Origin = null);

// What kind of input a paste is. Order matters: a single Spotify playlist link is a link, many track links are a list.
public enum ImportKind { None, SpotifyPlaylist, SpotifyAlbum, SpotifyTracks, YouTube, Deezer, AppleMusic, Csv, Text }

public static class ImportReaders
{
    public const int TrackLimit = MusicLibraryStore.PlaylistEntryLimit;
    private static Regex Rx(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex SpotifyLink = Rx(@"(?:open\.spotify\.com/(?:intl-[a-z-]+/)?(playlist|album)/|spotify:(playlist|album):)([A-Za-z0-9]{22})\b");
    private static readonly Regex SpotifyTrack = Rx(@"(?:open\.spotify\.com/(?:intl-[a-z-]+/)?track/|spotify:track:)([A-Za-z0-9]{22})\b");
    private static readonly Regex YouTubeList = Rx(@"(?:youtube\.com|youtu\.be)/\S*?[?&]list=([A-Za-z0-9_-]{10,64})\b");
    private static readonly Regex DeezerPlaylist = Rx(@"deezer\.com/(?:[a-z]{2}/)?playlist/(\d{1,15})\b");
    // music.apple.com/<storefront>/playlist/<name>/pl.<id> (Apple's own and shared user playlists, pl.u-...) and
    // .../album/<name>/<id>. A link to one song of an album (?i=) is not taken for the whole album.
    private static readonly Regex AppleMusicLink = Rx(@"\Ahttps?://(?:embed\.)?music\.apple\.com/([a-z]{2})/(playlist|album)/(?:[^/?#\s]+/)?(pl\.(?:u-)?[A-Za-z0-9]{8,64}|\d{1,15})(?:[/?#][^\s]*)?\z");
    private static readonly Regex AppleMusicRef = new(@"\A[a-z]{2}/(?:playlist/pl\.(?:u-)?[A-Za-z0-9]{8,64}|album/\d{1,15})\z", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex Meta = Rx(@"<meta\s+(?:property|name)=""([^""]+)""\s+content=""([^""]*)""");

    public static (ImportKind Kind, string Ref) Detect(string? input)
    {
        var text = (input ?? "").Trim();
        if (text.Length == 0) return (ImportKind.None, "");
        var lines = Lines(text).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var tracks = lines.Count(l => SpotifyTrack.IsMatch(l));
        if (tracks > 0 && tracks >= lines.Length / 2) return (ImportKind.SpotifyTracks, "");
        if (lines.Length == 1 && SpotifyLink.Match(text) is { Success: true } spotify)
            return ((spotify.Groups[1].Success ? spotify.Groups[1].Value : spotify.Groups[2].Value).ToLowerInvariant() == "album" ? ImportKind.SpotifyAlbum : ImportKind.SpotifyPlaylist, spotify.Groups[3].Value);
        if (lines.Length == 1 && YouTubeList.Match(text) is { Success: true } youtube) return (ImportKind.YouTube, youtube.Groups[1].Value);
        if (lines.Length == 1 && DeezerPlaylist.Match(text) is { Success: true } deezer) return (ImportKind.Deezer, deezer.Groups[1].Value);
        if (lines.Length == 1 && AppleMusicRefOf(text) is { } apple) return (ImportKind.AppleMusic, apple);
        if (lines.Length >= 2 && (Header(SplitCsv(lines[0])) ?? Header(SplitCsv(lines[0], ';')) ?? Header(SplitCsv(lines[0], '\t'))) is { Title: >= 0 }) return (ImportKind.Csv, "");
        return lines.Length == 1 && Uri.TryCreate(text, UriKind.Absolute, out _) ? (ImportKind.None, "") : (ImportKind.Text, "");
    }

    // "us/playlist/pl.xxx" or "us/album/123": the page's address on music.apple.com, rebuilt from the checked parts only.
    private static string? AppleMusicRefOf(string link)
    {
        var m = AppleMusicLink.Match(link);
        if (!m.Success || Regex.IsMatch(link, @"[?&]i=\d", RegexOptions.None, TimeSpan.FromSeconds(1))) return null;
        var kind = m.Groups[2].Value.ToLowerInvariant();
        var id = m.Groups[3].Value;
        // A playlist id never looks like an album's number and the other way round.
        if (kind == "playlist" != id.StartsWith("pl.", StringComparison.Ordinal)) return null;
        var reference = m.Groups[1].Value.ToLowerInvariant() + "/" + kind + "/" + id;
        // Kept only in the exact form a stored source is checked against, so "Import again" works later.
        return AppleMusicRef.IsMatch(reference) ? reference : null;
    }

    // Classic Mac exports (the Music app's text export) end lines with a lone carriage return.
    private static string Lines(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    // The source of a playlist that can be read again later, for re-import: "spotify:playlist:ID" and the like.
    public static string? SourceOf(ImportKind kind, string reference) => kind switch
    {
        ImportKind.SpotifyPlaylist => "spotify:playlist:" + reference,
        ImportKind.SpotifyAlbum => "spotify:album:" + reference,
        ImportKind.YouTube => "youtube:" + reference,
        ImportKind.Deezer => "deezer:" + reference,
        ImportKind.AppleMusic => "applemusic:" + reference,
        _ => null
    };

    public static (ImportKind Kind, string Ref)? FromSource(string? source) => source?.Split(':', 2) switch
    {
        ["spotify", var rest] when rest.Split(':') is [var kind and ("playlist" or "album"), var id] && Regex.IsMatch(id, @"\A[A-Za-z0-9]{22}\z", RegexOptions.None, TimeSpan.FromSeconds(1))
            => (kind == "album" ? ImportKind.SpotifyAlbum : ImportKind.SpotifyPlaylist, id),
        ["youtube", var id] when Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{10,64}\z", RegexOptions.None, TimeSpan.FromSeconds(1)) => (ImportKind.YouTube, id),
        ["deezer", var id] when Regex.IsMatch(id, @"\A\d{1,15}\z", RegexOptions.None, TimeSpan.FromSeconds(1)) => (ImportKind.Deezer, id),
        ["applemusic", var path] when AppleMusicRef.IsMatch(path) => (ImportKind.AppleMusic, path),
        _ => null
    };

    public static string Clip(string? text, int length = 200)
    {
        var plain = Regex.Replace(WebUtility.HtmlDecode(text ?? ""), @"[\u0000-\u001F<>]", " ", RegexOptions.None, TimeSpan.FromSeconds(1)).Trim();
        return plain.Length > length ? plain[..length] : plain;
    }

    // Spotify's embed player page carries the list (title, artists, length) as JSON. It stops at 100 songs; the playlist
    // page says how many there really are.
    public static (string Name, List<ImportTrack> Tracks) ParseSpotifyEmbed(string html)
    {
        var json = Regex.Match(html, @"<script id=""__NEXT_DATA__""[^>]*>(.*?)</script>", RegexOptions.Singleline, TimeSpan.FromSeconds(2));
        if (!json.Success) throw new ProviderException("Spotify did not send the playlist.");
        using var document = JsonDocument.Parse(json.Groups[1].Value);
        if (!Path(document.RootElement, "props.pageProps.state.data.entity", out var entity)) throw new ProviderException("Spotify does not share this playlist.");
        var tracks = new List<ImportTrack>();
        if (entity.TryGetProperty("trackList", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var item in list.EnumerateArray().Take(TrackLimit))
            {
                if (Text(item, "title") is not { Length: > 0 } title || Text(item, "subtitle") is not { Length: > 0 } subtitle) continue;
                // Artists are separated by a comma and a no-break space, so "Earth, Wind & Fire" stays whole.
                var artist = subtitle.Split(",\u00A0")[0].Replace('\u00A0', ' ').Trim();
                int? ms = item.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetInt32(out var n) && n > 0 ? n : null;
                tracks.Add(new ImportTrack(Clip(title), Clip(artist), null, ms, null));
            }
        return (Clip(Text(entity, "name") ?? Text(entity, "title") ?? "Spotify playlist"), tracks);
    }

    // The embed page also hands the visitor an anonymous token for Spotify's own player API, which reads the songs past 100.
    private static readonly Regex SpotifyTokenShape = new(@"\A[A-Za-z0-9_-]{20,1000}\z", RegexOptions.None, TimeSpan.FromSeconds(1));
    public static string? SpotifyEmbedToken(string html)
    {
        var json = Regex.Match(html, @"<script id=""__NEXT_DATA__""[^>]*>(.*?)</script>", RegexOptions.Singleline, TimeSpan.FromSeconds(2));
        if (!json.Success) return null;
        try
        {
            using var document = JsonDocument.Parse(json.Groups[1].Value);
            return Path(document.RootElement, "props.pageProps.state.settings.session", out var session)
                && Text(session, "accessToken") is { } token && SpotifyTokenShape.IsMatch(token) ? token : null;
        }
        catch (JsonException) { return null; }
    }

    // One page of a playlist from the player API: its songs (episodes and local files left out), how many it has in all (0
    // when not said), how many items the page held, and the offset the page says it starts at (null when not said).
    // A retired saved query ("PersistedQueryNotFound"), a missing playlist and any other answer without items are refused.
    public static (List<ImportTrack> Tracks, int Total, int Items, int? Offset) ParseSpotifyPlaylistPage(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (!Path(document.RootElement, "data.playlistV2.content", out var content) || !content.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new ProviderException("Spotify did not send the rest of the playlist.");
        var total = content.TryGetProperty("totalCount", out var count) && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var n) && n >= 0 ? n : 0;
        int? offset = Path(content, "pagingInfo", out var paging) && paging.TryGetProperty("offset", out var o) && o.ValueKind == JsonValueKind.Number && o.TryGetInt32(out var at) ? at : null;
        var tracks = new List<ImportTrack>();
        foreach (var item in items.EnumerateArray().Take(TrackLimit))
        {
            if (!Path(item, "itemV2.data", out var song) || Text(song, "__typename") != "Track" || Text(song, "name") is not { Length: > 0 } title) continue;
            var artist = song.TryGetProperty("artists", out var artists) && artists.ValueKind == JsonValueKind.Object && artists.TryGetProperty("items", out var list)
                && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0 && Path(list[0], "profile", out var profile) ? Text(profile, "name") : null;
            if (artist is not { Length: > 0 }) continue;
            var album = Path(song, "albumOfTrack", out var release) ? Text(release, "name") : null;
            int? ms = Path(song, "trackDuration", out var length) && length.TryGetProperty("totalMilliseconds", out var d) && d.ValueKind == JsonValueKind.Number
                && d.TryGetInt32(out var x) && x > 0 ? x : null;
            tracks.Add(new ImportTrack(Clip(title), Clip(artist), album is { Length: > 0 } ? Clip(album) : null, ms, null));
        }
        return (tracks, total, items.GetArrayLength(), offset);
    }

    // Reads a playlist page by page from the player API; page(offset) fetches one. It stops at the end of the playlist (a short
    // or empty page, or the count it gave), at the track limit, or at a page that starts somewhere else than asked (the same
    // page over and over would otherwise fill the playlist with copies). The first page failing fails the read; a later one
    // failing keeps what was read, marked incomplete.
    public const int SpotifyPageSize = 100;
    public static async Task<(List<ImportTrack> Tracks, int Total, bool Complete)> ReadSpotifyPagesAsync(Func<int, Task<string>> page, CancellationToken ct)
    {
        var tracks = new List<ImportTrack>();
        var total = 0;
        for (var offset = 0; offset < TrackLimit; offset += SpotifyPageSize)
        {
            try
            {
                var read = ParseSpotifyPlaylistPage(await page(offset));
                if (read.Offset is { } at && at != offset) throw new ProviderException("Spotify sent the wrong part of the playlist.");
                tracks.AddRange(read.Tracks);
                total = Math.Max(total, read.Total);
                if (read.Items < SpotifyPageSize || total > 0 && offset + SpotifyPageSize >= total) return (Trim(tracks), total, true);
            }
            catch (Exception ex) when (offset > 0 && !ct.IsCancellationRequested && ex is ProviderException or HttpRequestException or JsonException or TaskCanceledException) { return (Trim(tracks), total, false); }
        }
        return (Trim(tracks), total, true);
        static List<ImportTrack> Trim(List<ImportTrack> list) => list.Count > TrackLimit ? list.Take(TrackLimit).ToList() : list;
    }

    public static int? SpotifyTotal(string html)
    {
        var state = Regex.Match(html, @"<script id=""initialState"" type=""text/plain"">([A-Za-z0-9+/=]+)</script>", RegexOptions.None, TimeSpan.FromSeconds(2));
        if (!state.Success) return null;
        try
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(state.Groups[1].Value));
            return Regex.Match(text, @"""totalCount"":(\d{1,6})", RegexOptions.None, TimeSpan.FromSeconds(2)) is { Success: true } m ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null;
        }
        catch (FormatException) { return null; }
    }

    public static List<string> SpotifyTrackIds(string text) => SpotifyTrack.Matches(text).Select(m => m.Groups[1].Value).Distinct().Take(TrackLimit).ToList();

    // A Spotify song page describes itself in meta tags: title, "Artist · Album · Song · Year", length in seconds.
    public static ImportTrack? ParseSpotifyTrackPage(string html)
    {
        var meta = Meta.Matches(html).GroupBy(m => m.Groups[1].Value).ToDictionary(g => g.Key, g => WebUtility.HtmlDecode(g.First().Groups[2].Value));
        if (meta.GetValueOrDefault("og:title") is not { Length: > 0 } title) return null;
        var parts = meta.GetValueOrDefault("og:description")?.Split(" · ") ?? [];
        // The whole artist line is kept ("Earth, Wind & Fire" or "A, B"); matching tries it whole, then its first name.
        var artist = meta.GetValueOrDefault("music:musician_description") is { Length: > 0 } named ? named : parts.FirstOrDefault();
        if (artist is not { Length: > 0 }) return null;
        int? ms = int.TryParse(meta.GetValueOrDefault("music:duration"), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds > 0 ? seconds * 1000 : null;
        return new ImportTrack(Clip(title), Clip(artist.Trim()), parts.Length >= 3 ? Clip(parts[1]) : null, ms, null);
    }

    // yt-dlp's flat listing of a YouTube or YouTube Music playlist, one tab-separated line per video: playlist title,
    // video title, channel, length in seconds. Music uploads come from "Artist - Topic" channels with the bare title;
    // other videos usually say "Artist - Title".
    public static (string Name, List<ImportTrack> Tracks) ParseYouTube(string lines)
    {
        var name = "YouTube playlist";
        var tracks = new List<ImportTrack>();
        foreach (var line in lines.Split('\n').Take(TrackLimit))
        {
            if (line.TrimEnd('\r').Split('\t') is not [var playlist, var title, var channel, var length]) continue;
            if (playlist is { Length: > 0 } and not "NA") name = playlist;
            if (title.Length == 0 || title is "NA" or "[Private video]" or "[Deleted video]") continue;
            channel = channel is "NA" ? "" : channel.Trim();
            int? ms = double.TryParse(length, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds > 0 ? (int)(seconds * 1000) : null;
            var bare = title.Split(" | ")[0];
            var (artist, song) = channel.EndsWith(" - Topic", StringComparison.Ordinal) ? (channel[..^8], title) : SplitArtist(bare) ?? (channel, bare);
            if (artist.Length == 0) continue;
            tracks.Add(new ImportTrack(Clip(CleanVideoTitle(song)), Clip(artist), null, ms, null, Clip(CleanVideoTitle(title) + " " + channel)));
        }
        return (Clip(name), tracks);
    }

    // Video titles carry extras after a "|" (film, cast, label) and words like "(Official Video)" or "Visualiser".
    public static string CleanVideoTitle(string title)
    {
        var first = title.Split(" | ")[0];
        var clean = Regex.Replace(first, @"\s*[(\[]?\s*(?:official\s+)?(?:music\s+|lyric(?:al)?\s+|full\s+)?(?:video(?:\s+klip)?|audio|lyrics?|visuali[sz]er|mv|hd|4k|full\s+song)\s*[)\]]?\s*\z", "",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        clean = Regex.Replace(clean, @"\s*[(\[](?:official\s+)?(?:music\s+)?(?:video|audio|lyrics?|lyric video|visuali[sz]er|hd|4k)[)\]]\s*", " ", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)).Trim();
        return clean.Length > 0 ? clean : title.Trim();
    }

    // A Deezer playlist page of its tracks; ISRCs make these exact.
    public static (List<ImportTrack> Tracks, bool More) ParseDeezerTracks(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("error", out _)) throw new ProviderException("Deezer does not share this playlist.");
        var tracks = new List<ImportTrack>();
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            foreach (var t in data.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.Object).Take(TrackLimit))
            {
                if (Text(t, "title") is not { Length: > 0 } title || !t.TryGetProperty("artist", out var artist) || Text(artist, "name") is not { Length: > 0 } name) continue;
                var album = t.TryGetProperty("album", out var a) ? Text(a, "title") : null;
                int? ms = t.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetInt32(out var s) && s > 0 ? s * 1000 : null;
                var isrc = Text(t, "isrc")?.ToUpperInvariant();
                tracks.Add(new ImportTrack(Clip(title), Clip(name), album is null ? null : Clip(album), ms, isrc is { Length: 12 } ? isrc : null));
            }
        return (tracks, root.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String);
    }

    public static string DeezerName(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object || document.RootElement.TryGetProperty("error", out _)) throw new ProviderException("Deezer does not share this playlist.");
        return Clip(Text(document.RootElement, "title") ?? "Deezer playlist");
    }

    // An Apple Music playlist or album page carries its songs as JSON for the web app: title, artists, album and length.
    // It holds up to 300 songs; a longer playlist says it has more (the web app asks Apple's API, which needs a key).
    public static (string Name, List<ImportTrack> Tracks, bool More) ParseAppleMusic(string html)
    {
        var json = Regex.Match(html, @"<script type=""application/json"" id=""serialized-server-data"">(.*?)</script>", RegexOptions.Singleline, TimeSpan.FromSeconds(2));
        if (!json.Success) throw new ProviderException("Apple Music did not send the playlist.");
        using var document = JsonDocument.Parse(json.Groups[1].Value, new JsonDocumentOptions { MaxDepth = 128 });
        var root = document.RootElement;
        var first = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var all) && all.ValueKind == JsonValueKind.Array && all.GetArrayLength() > 0 ? all[0] : default;
        var page = first.ValueKind == JsonValueKind.Object && first.TryGetProperty("data", out var inner) && inner.ValueKind == JsonValueKind.Object ? inner : default;
        if (page.ValueKind != JsonValueKind.Object || !page.TryGetProperty("sections", out var sections) || sections.ValueKind != JsonValueKind.Array)
            throw new ProviderException("Apple Music does not share this playlist.");
        var albumPage = first.TryGetProperty("intent", out var intent) && Text(intent, "$kind") == "AlbumDetailPageIntent";
        JsonElement? Section(string kind) => sections.EnumerateArray().Where(s => Text(s, "itemKind") == kind && s.TryGetProperty("items", out var i) && i.ValueKind == JsonValueKind.Array)
            .Select(s => (JsonElement?)s.GetProperty("items")).FirstOrDefault();
        static string? FirstLink(JsonElement e, string key) => e.TryGetProperty(key, out var links) && links.ValueKind == JsonValueKind.Array && links.GetArrayLength() > 0 ? Text(links[0], "title") : null;
        var header = Section("containerDetailHeaderLockup") is { } h && h.GetArrayLength() > 0 && h[0].ValueKind == JsonValueKind.Object ? h[0] : default;
        var name = header.ValueKind == JsonValueKind.Object ? Text(header, "title") : null;
        var album = albumPage ? name : null;
        var albumArtist = album is not null && header.ValueKind == JsonValueKind.Object ? FirstLink(header, "subtitleLinks") : null;
        if (Section("trackLockup") is not { } items) throw new ProviderException("Apple Music does not share this playlist.");
        var tracks = new List<ImportTrack>();
        foreach (var item in items.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object).Take(TrackLimit))
        {
            // The first artist link is one artist ("Earth, Wind & Fire" whole); artistName joins them all.
            if (Text(item, "title") is not { Length: > 0 } title || (FirstLink(item, "subtitleLinks") ?? Text(item, "artistName") ?? albumArtist) is not { Length: > 0 } artist) continue;
            int? ms = item.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetInt32(out var n) && n > 0 ? n : null;
            var from = FirstLink(item, "tertiaryLinks") ?? album;
            tracks.Add(new ImportTrack(Clip(title), Clip(artist), from is null ? null : Clip(from), ms, null));
        }
        var more = page.TryGetProperty("nextIntent", out var next) && next.ValueKind == JsonValueKind.Object;
        return (Clip(name is { Length: > 0 } ? name : album is null ? "Apple Music playlist" : "Apple Music album"), tracks, more);
    }

    // The Music app's (and iTunes') "Export Playlist" or "Export Library" as XML: a property list of all songs by id,
    // and each playlist as a list of ids. The built-in lists (Library, Music, Downloaded) and folders are left out.
    public static List<ImportList> ParseMusicAppXml(string xml)
    {
        XDocument document;
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = 64_000_000 };
        using (var reader = XmlReader.Create(new StringReader(xml), settings)) document = XDocument.Load(reader);
        static Dictionary<string, XElement> Dict(XElement? dict)
        {
            var result = new Dictionary<string, XElement>(StringComparer.Ordinal);
            if (dict?.Name.LocalName != "dict") return result;
            var children = dict.Elements().ToList();
            for (var i = 0; i + 1 < children.Count; i++)
                if (children[i].Name.LocalName == "key") { result.TryAdd(children[i].Value, children[i + 1]); i++; }
            return result;
        }
        static string? Str(Dictionary<string, XElement> d, string key) => d.GetValueOrDefault(key) is { } e && e.Name.LocalName is "string" or "integer" && e.Value.Trim() is { Length: > 0 } v ? v : null;
        static bool True(Dictionary<string, XElement> d, string key) => d.GetValueOrDefault(key)?.Name.LocalName == "true";
        var top = Dict(document.Root?.Elements().FirstOrDefault());
        if (!top.ContainsKey("Tracks") && !top.ContainsKey("Playlists"))
            throw new ProviderException("This file is not a Music app export. In the Music app use File > Library > Export Playlist.");
        var songs = new Dictionary<string, ImportTrack>(StringComparer.Ordinal);
        foreach (var (id, value) in Dict(top.GetValueOrDefault("Tracks")))
        {
            var song = Dict(value);
            if (songs.Count >= 100_000) break;
            if (Str(song, "Name") is not { } title || (Str(song, "Artist") ?? Str(song, "Album Artist")) is not { } artist) continue;
            int? ms = int.TryParse(Str(song, "Total Time"), NumberStyles.None, CultureInfo.InvariantCulture, out var t) && t > 0 ? t : null;
            songs[id] = new ImportTrack(Clip(title), Clip(artist), Str(song, "Album") is { } album ? Clip(album) : null, ms, null);
        }
        var lists = new List<ImportList>();
        if (top.GetValueOrDefault("Playlists") is { } playlists)
            foreach (var playlist in playlists.Elements().Select(Dict))
            {
                if (lists.Count >= MusicLibraryStore.PlaylistLimit) break;
                if (True(playlist, "Master") || True(playlist, "Folder") || playlist.ContainsKey("Distinguished Kind") || playlist.GetValueOrDefault("Visible")?.Name.LocalName == "false") continue;
                var tracks = (playlist.GetValueOrDefault("Playlist Items")?.Elements() ?? []).Select(e => Str(Dict(e), "Track ID")).OfType<string>()
                    .Select(id => songs.GetValueOrDefault(id)).OfType<ImportTrack>().Take(TrackLimit).ToList();
                if (tracks.Count > 0) lists.Add(new ImportList(Clip(Str(playlist, "Name") ?? "Music playlist"), tracks, null, Origin: "the Music app"));
            }
        if (lists.Count == 0) throw new ProviderException("No playlist with songs was found in this file. In the Music app use File > Library > Export Playlist.");
        return lists;
    }

    // An export file opened on the import page: the Music app's XML, or Spotify's JSON.
    public static List<ImportList> ParseExport(string text) => text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n').StartsWith('<') ? ParseMusicAppXml(text) : ParseSpotifyExport(text);

    // "Artist - Title" (or with an en dash), one song per line. Numbering like "1. " in front is ignored.
    public static List<ImportTrack> ParseText(string text) => text.Split('\n').Select(line => Regex.Replace(line.Trim(), @"\A\d{1,4}[.)]\s+", "", RegexOptions.None, TimeSpan.FromSeconds(1)))
        .Select(line => SplitArtist(line) is { } pair ? new ImportTrack(Clip(pair.Title), Clip(pair.Artist), null, null, null) : null).OfType<ImportTrack>().Take(TrackLimit).ToList();

    private static (string Artist, string Title)? SplitArtist(string line)
    {
        var m = Regex.Match(line, @"\A(.+?)\s+[-–]\s+(.+)\z", RegexOptions.None, TimeSpan.FromSeconds(1));
        return m.Success && m.Groups[1].Value.Trim().Length > 0 && m.Groups[2].Value.Trim().Length > 0 ? (m.Groups[1].Value.Trim(), m.Groups[2].Value.Trim()) : null;
    }

    // Exportify, TuneMyMusic, Soundiiz and similar exports: a header row names the columns.
    public sealed record CsvColumns(int Title, int Artist, int Album, int Duration, int Isrc);
    public static CsvColumns? Header(IReadOnlyList<string> header)
    {
        int Find(params string[] names)
        {
            for (var i = 0; i < header.Count; i++) if (names.Contains(header[i].Trim().Trim('"').TrimStart('\uFEFF').ToLowerInvariant())) return i;
            return -1;
        }
        // "Name", "Artist" and "Time" (seconds) are the Music app's and iTunes' text export.
        var title = Find("track name", "track", "title", "song", "song name", "name");
        var artist = Find("artist name(s)", "artist name", "artist", "artists", "artist(s)");
        return title < 0 || artist < 0 ? null : new CsvColumns(title, artist, Find("album name", "album"), Find("duration (ms)", "duration_ms", "duration", "time", "total time"), Find("isrc"));
    }

    public static List<ImportTrack> ParseCsv(string text)
    {
        var rows = Lines(text).Split('\n').Where(l => l.Trim().Length > 0).ToList();
        if (rows.Count < 2) return [];
        // The separator is the header's: a semicolon or tab file keeps commas inside its cells.
        var counts = new[] { ',', ';', '\t' }.Select(c => (Separator: c, Count: rows[0].Count(x => x == c))).ToList();
        var separator = counts.MaxBy(c => c.Count).Count > 0 ? counts.MaxBy(c => c.Count).Separator : ',';
        if (Header(SplitCsv(rows[0], separator)) is not { } columns) return [];
        var tracks = new List<ImportTrack>();
        foreach (var row in rows.Skip(1).Take(TrackLimit))
        {
            var cells = SplitCsv(row, separator);
            string? Cell(int at) => at >= 0 && at < cells.Count && cells[at].Trim() is { Length: > 0 } value ? value : null;
            if (Cell(columns.Title) is not { } title || Cell(columns.Artist) is not { } artists) continue;
            var duration = Cell(columns.Duration) is { } d && double.TryParse(d, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && number > 0
                ? (int?)(number > 36000 ? number : number * 1000) : null;
            var isrc = Cell(columns.Isrc)?.ToUpperInvariant();
            tracks.Add(new ImportTrack(Clip(title), Clip(artists.Trim()), Cell(columns.Album) is { } album ? Clip(album) : null, duration, isrc is { Length: 12 } ? isrc : null));
        }
        return tracks;
    }

    public static List<string> SplitCsv(string line, char separator = ',')
    {
        var cells = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { cell.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else cell.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == separator) { cells.Add(cell.ToString()); cell.Clear(); }
            else cell.Append(c);
        }
        cells.Add(cell.ToString());
        return cells;
    }

    // Spotify's "Download your data" export: Playlist1.json (your playlists) and YourLibrary.json (Liked Songs).
    public static List<ImportList> ParseSpotifyExport(string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
        var root = document.RootElement;
        var lists = new List<ImportList>();
        // Other files from the same export (StreamingHistory, a JSON array) are not playlists.
        if (root.ValueKind != JsonValueKind.Object) throw new ProviderException("This file is not a Spotify playlist export. Use Playlist1.json or YourLibrary.json from Spotify's \"Download your data\".");
        if (root.TryGetProperty("playlists", out var playlists) && playlists.ValueKind == JsonValueKind.Array)
            foreach (var playlist in playlists.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.Object).Take(MusicLibraryStore.PlaylistLimit))
            {
                var tracks = new List<ImportTrack>();
                if (playlist.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                    foreach (var item in items.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object).Take(TrackLimit))
                        if (item.TryGetProperty("track", out var t) && t.ValueKind == JsonValueKind.Object && Text(t, "trackName") is { Length: > 0 } title && Text(t, "artistName") is { Length: > 0 } artist)
                            tracks.Add(new ImportTrack(Clip(title), Clip(artist), Text(t, "albumName") is { } album ? Clip(album) : null, null, null));
                lists.Add(new ImportList(Clip(Text(playlist, "name") ?? "Spotify playlist"), tracks, null, Origin: "Spotify"));
            }
        if (root.TryGetProperty("tracks", out var liked) && liked.ValueKind == JsonValueKind.Array)
        {
            var tracks = liked.EnumerateArray().Take(TrackLimit).Select(t => Text(t, "track") is { Length: > 0 } title && Text(t, "artist") is { Length: > 0 } artist
                ? new ImportTrack(Clip(title), Clip(artist), Text(t, "album") is { } album ? Clip(album) : null, null, null) : null).OfType<ImportTrack>().ToList();
            if (tracks.Count > 0) lists.Add(new ImportList("Liked Songs", tracks, null, Origin: "Spotify"));
        }
        if (lists.Count == 0) throw new ProviderException("This file is not a Spotify playlist export. Use Playlist1.json or YourLibrary.json from Spotify's \"Download your data\".");
        return lists;
    }

    private static string? Text(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    // Follows dotted keys ("data.playlistV2.content") through objects; true when an object is at the end.
    private static bool Path(JsonElement root, string keys, out JsonElement found)
    {
        found = root;
        foreach (var key in keys.Split('.'))
            if (found.ValueKind != JsonValueKind.Object || !found.TryGetProperty(key, out found)) return false;
        return found.ValueKind == JsonValueKind.Object;
    }
}
