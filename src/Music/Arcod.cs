using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace StreamFin;

public sealed record ArcodHit(long Id, string Title, string? Version, string Artist, string? Isrc, int Duration, bool Streamable, ReplayGain? Gain = null);

// Qobuz FLAC from arcod.xyz, no account needed. A free third-party site that may close, so it is off by default and
// only asked for songs someone is playing.
public sealed class Arcod(SafeHttp http, ILogger<Arcod> logger)
{
    public const string Host = "arcod.xyz";
    public const string StreamHost = "api.arcod.xyz";
    // CD quality: Hi-Res files are two to three times larger.
    private const int Quality = 6;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    // Links carry no visible expiry.
    private static readonly TimeSpan LinkLife = TimeSpan.FromMinutes(30);
    // "" marks a song ARCOD does not have.
    private static readonly MemoryCache Ids = new(new MemoryCacheOptions { SizeLimit = 20000 });
    private static readonly MemoryCache Reasons = new(new MemoryCacheOptions { SizeLimit = 20000 });
    // Players, apps and Jellyfin ask for one song several times at once.
    private static readonly ConcurrentDictionary<string, Lazy<Task<AudioTicket?>>> Looking = new();
    private static readonly Regex Link = new(@"\A\?t=v1\.[A-Za-z0-9_-]{16,2000}\z", RegexOptions.None, TimeSpan.FromSeconds(1));
    private readonly CatalogBreaker breaker = new() { Name = "ARCOD", Logger = logger };

    public static bool On => Plugin.Instance?.Configuration is { MusicArcod: true };
    public SourceStatus Status(DateTime now) => breaker.Status(now);
    public bool Allow(DateTime now) => breaker.Allow(now);
    public bool Usable => breaker.Usable(DateTime.UtcNow);

    public static bool IsStream(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && uri.IdnHost == StreamHost && uri.AbsolutePath == "/v2/stream/play" && uri.Fragment.Length == 0 && Link.IsMatch(uri.Query);

    public static Uri SearchUri(string query) => new($"https://{Host}/api/get-music?q={Uri.EscapeDataString(query)}&offset=0");
    public static Uri TicketUri(long id) => new($"https://{Host}/api/player/stream/{id.ToString(CultureInfo.InvariantCulture)}?quality={Quality}");

    public static bool Missing(string trackId) => Ids.TryGetValue<string>(trackId, out var id) && id == "";

    public static string? Reason(string trackId) => Reasons.TryGetValue<string>(trackId, out var reason) ? reason : null;

    private static void Remember(string trackId, string reason) =>
        Reasons.Set(trackId, reason, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(30) });

    // The shared lookup runs on its own clock, so one caller hanging up does not cancel it for the others.
    public async Task<AudioTicket?> FindAsync(MusicTrack track, CancellationToken ct)
    {
        var lookup = Looking.GetOrAdd(track.Id, id => new Lazy<Task<AudioTicket?>>(() => Task.Run(async () =>
        {
            try { return await LookAsync(track, CancellationToken.None); }
            finally { Looking.TryRemove(id, out _); }
        })));
        try { return await lookup.Value.WaitAsync(ct); }
        catch (OperationCanceledException) { return null; }
    }

    private async Task<AudioTicket?> LookAsync(MusicTrack track, CancellationToken ct)
    {
        if (!breaker.Allow(DateTime.UtcNow))
        {
            Remember(track.Id, "ARCOD is not answering");
            return null;
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Patience);
        var started = DateTime.UtcNow;
        try
        {
            if (await MatchAsync(track, limit.Token) is not long id)
            {
                Remember(track.Id, "ARCOD does not have it");
                return null;
            }
            string json;
            try { json = await TextAsync(TicketUri(id), limit.Token); }
            catch (SourceStatusException ex) when (ex.Status == 404)
            {
                // Listed but not streamable here.
                breaker.Success(DateTime.UtcNow);
                Remember(track.Id, "ARCOD lists it but cannot stream it");
                return null;
            }
            if (ParseTicket(json, id) is not { } upstream) throw new ProviderException("ARCOD gave an unexpected audio address.");
            var left = Patience - (DateTime.UtcNow - started);
            using var response = await SafeHttp.PatientAsync(() => http.MediaAsync(upstream, left > TimeSpan.FromSeconds(1) ? left : TimeSpan.FromSeconds(1), limit.Token, "bytes=0-3"),
                limit.Token, attempts: 2);
            if (response.StatusCode != HttpStatusCode.PartialContent) throw new SourceStatusException((int)response.StatusCode);
            var head = await response.Content.ReadAsByteArrayAsync(limit.Token);
            if (head.Length < 4 || !head.AsSpan(0, 4).SequenceEqual("fLaC"u8)) throw new ProviderException("ARCOD sent something other than FLAC.");
            long? size = response.Content.Headers.ContentRange?.Length is long whole and > 0 and <= MusicCache.SongLimit ? whole : null;
            breaker.Success(DateTime.UtcNow, DateTime.UtcNow - started);
            Reasons.Remove(track.Id);
            return new AudioTicket(track.Id, "arcod", upstream, "flac", size is long s && track.DurationMs is > 0 ? (int)Math.Round(s * 8.0 / track.DurationMs.Value) : null, size,
                DateTimeOffset.UtcNow + LinkLife);
        }
        catch (Exception ex) when (ex is ProviderException or HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            var cause = ex is RateLimitedException ? "HTTP 429" : CatalogBreaker.Cause(ex);
            breaker.Failure(DateTime.UtcNow, cause);
            Remember(track.Id, ex is SourceStatusException { Status: 401 or 403 } ? "ARCOD refused to send it (it may now ask for an account)"
                : ex is ProviderException { Message: var message } && message.StartsWith("ARCOD", StringComparison.Ordinal) ? message.TrimEnd('.')
                : "ARCOD could not send it (" + cause + ")");
            logger.LogInformation("StreamFin music: ARCOD has no copy of {Track} ({Reason})", track.Id, cause);
            return null;
        }
    }

    public async Task<string?> TestAsync(CancellationToken ct)
    {
        if (!On) return "ARCOD is switched off.";
        var track = new MusicTrack("test", "One More Time", [new MusicArtistRef("test", "Daft Punk")], "test", null, 320_000, "GBDUW0000053", false, null, null);
        Ids.Remove(track.Id);
        Reasons.Remove(track.Id);
        return await FindAsync(track, ct) is not null ? null : (Reason(track.Id) ?? "ARCOD did not answer in time") + ".";
    }

    private async Task<long?> MatchAsync(MusicTrack track, CancellationToken ct)
    {
        if (Ids.TryGetValue<string>(track.Id, out var known)) return long.TryParse(known, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
        // No name search when the ISRC misses: it would only find other versions.
        var query = track.Isrc is { } isrc ? isrc : track.Artists.Count > 0 ? $"{track.Artists[0].Name} {MusicAudio.Bare(track.Title)}" : null;
        if (query is null || track.DurationMs is not > 0) return null;
        var hit = Pick(ParseSearch(await TextAsync(SearchUri(query), ct)), track);
        Ids.Set(track.Id, hit?.Id.ToString(CultureInfo.InvariantCulture) ?? "", new MemoryCacheEntryOptions
            { Size = 1, AbsoluteExpirationRelativeToNow = hit is null ? TimeSpan.FromHours(6) : TimeSpan.FromDays(1) });
        if (hit is null) logger.LogInformation("StreamFin music: ARCOD has no song that matches {Track}", track.Id);
        // ARCOD's files carry no tags, so the search answer is the only place the gain is found.
        else if (hit.Gain is { } gain) MusicGain.Remember(track.Id, gain);
        return hit?.Id;
    }

    // A short burst of 429s clears in a moment.
    private async Task<string> TextAsync(Uri uri, CancellationToken ct)
    {
        try { return await http.TextAsync(uri, ct, limit: Patience); }
        catch (RateLimitedException ex) when (ex.RetryAfter is not { } asked || asked <= TimeSpan.FromSeconds(3))
        {
            await Task.Delay(ex.RetryAfter is { } wait && wait > TimeSpan.Zero ? wait : TimeSpan.FromSeconds(2), ct);
            return await http.TextAsync(uri, ct, limit: Patience);
        }
    }

    public static IReadOnlyList<ArcodHit> ParseSearch(string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("tracks", out var tracks) || tracks.ValueKind != JsonValueKind.Object
            || !tracks.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new ProviderException("ARCOD answered a search in an unexpected format.");
        var hits = new List<ArcodHit>();
        foreach (var item in items.EnumerateArray().Take(50))
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() : null;
            if (!item.TryGetProperty("id", out var idValue) || idValue.ValueKind != JsonValueKind.Number || !idValue.TryGetInt64(out var id) || id <= 0) continue;
            if (!item.TryGetProperty("duration", out var d) || d.ValueKind != JsonValueKind.Number || !d.TryGetInt32(out var duration) || duration <= 0) continue;
            var artist = item.TryGetProperty("performer", out var performer) && performer.ValueKind == JsonValueKind.Object ? Text(performer, "name") : null;
            var streamable = item.TryGetProperty("streamable", out var s) && s.ValueKind == JsonValueKind.True;
            double? Number(string name, double limit) => item.TryGetProperty("audio_info", out var info) && info.ValueKind == JsonValueKind.Object
                && info.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n) && Math.Abs(n) <= limit ? n : null;
            var gain = Number("replaygain_track_gain", 64) is { } g ? new ReplayGain(g, null, Number("replaygain_track_peak", 16) is >= 0 and var p ? p : null, null) : null;
            if (Text(item, "title") is { Length: > 0 } title)
                hits.Add(new ArcodHit(id, title, Text(item, "version") is { Length: > 0 } version ? version : null, artist ?? "", Text(item, "isrc")?.ToUpperInvariant(), duration, streamable, gain));
        }
        return hits;
    }

    // One recording on several albums can differ by its silences, hence 10 s for an ISRC match.
    public static ArcodHit? Pick(IReadOnlyList<ArcodHit> hits, MusicTrack track)
    {
        if (track.DurationMs is not > 0) return null;
        var seconds = track.DurationMs.Value / 1000.0;
        IEnumerable<ArcodHit> same;
        if (track.Isrc is { Length: > 0 } isrc)
            same = hits.Where(h => string.Equals(h.Isrc, isrc, StringComparison.OrdinalIgnoreCase) && Math.Abs(h.Duration - seconds) <= 10);
        else
        {
            var title = MusicAudio.Normalize(MusicAudio.Bare(track.Title));
            var artist = MusicAudio.Normalize(track.Artists.FirstOrDefault()?.Name ?? "");
            same = hits.Where(h => title.Length > 0 && artist.Length > 0 && Math.Abs(h.Duration - seconds) <= 3
                && MusicAudio.Normalize(MusicAudio.Bare(h.Version is null ? h.Title : $"{h.Title} ({h.Version})")) == title
                && MusicAudio.SameVersion(h.Version is null ? h.Title : $"{h.Title} ({h.Version})", track.Title)
                && (" " + MusicAudio.Normalize(h.Artist) + " ").Contains(" " + artist + " ", StringComparison.Ordinal));
        }
        return same.Where(h => h.Streamable).OrderBy(h => Math.Abs(h.Duration - seconds)).ThenBy(h => h.Version is null ? 0 : 1).FirstOrDefault();
    }

    public static Uri? ParseTicket(string json, long id)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        string? Text(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var sameSong = root.TryGetProperty("trackId", out var t) && (t.ValueKind == JsonValueKind.String && t.GetString() == id.ToString(CultureInfo.InvariantCulture)
            || t.ValueKind == JsonValueKind.Number && t.TryGetInt64(out var n) && n == id);
        if (!sameSong || Text("mimeType") != "audio/flac" || Text("url") is not { Length: < 4096 } url
            || !Uri.TryCreate(url, UriKind.Absolute, out var upstream) || !IsStream(upstream)) return null;
        return upstream;
    }
}
