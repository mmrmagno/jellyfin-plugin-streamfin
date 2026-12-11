using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace StreamFin;

// One playable copy of a song: where its bytes come from and what they are. A song keeps the source it started
// with for the whole play, because two sources' files never line up byte for byte.
public sealed record AudioTicket(string TrackId, string Source, Uri Upstream, string Container, int? Kbps = null, long? Size = null, DateTimeOffset? Expires = null)
{
    public bool Lossless => Container == "flac";
    // A copy on this server's disk with no address to fetch it again from.
    public bool Local => Upstream.IsFile;
    public string ContentType => MusicAudio.ContentType(Container);
}

public sealed record YouTubeHit(string Id, string Title, string Channel, double? Duration);

// Finds where a song can play from: this server's own copy first, then the sources in the configured order. A source
// that is down is skipped at once, and the search stays well inside the minute players wait for an answer.
public sealed class MusicAudio(SafeHttp http, MusicCatalog catalog, MusicCache songs, YtDlp tools, MonochromeHealth health, Arcod arcod, ILogger<MusicAudio> logger)
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(40);
    // A healthy catalog answers in well under this; past it, YouTube starts looking in parallel.
    private static readonly TimeSpan Head = TimeSpan.FromSeconds(4);
    private static readonly MemoryCache Tickets = new(new MemoryCacheOptions { SizeLimit = 20000 });
    private static readonly MemoryCache Matches = new(new MemoryCacheOptions { SizeLimit = 20000 });
    private static readonly MemoryCache Failures = new(new MemoryCacheOptions { SizeLimit = 20000 });
    // Why YouTube last had nothing for a song, so a play that fails can say so.
    private static readonly MemoryCache Reasons = new(new MemoryCacheOptions { SizeLimit = 20000 });
    // Players ask for one song several times at once; they share a single YouTube lookup.
    private static readonly ConcurrentDictionary<string, Task<AudioTicket?>> Searching = new();
    private readonly CatalogBreaker youtube = new() { Name = "YouTube", Logger = logger };

    public SourceStatus YouTubeStatus(DateTime now) => youtube.Status(now);

    public static string[] PlayOrder => Order(Plugin.Instance?.Configuration.MusicPlayOrder);
    public static bool YouTubeFirst => Array.IndexOf(PlayOrder, "youtube") < Array.IndexOf(PlayOrder, "monochrome");
    public static bool ArcodAhead => Arcod.On && Array.IndexOf(PlayOrder, "arcod") < Array.IndexOf(PlayOrder, "youtube");

    // An order saved before ARCOD existed gets it just ahead of YouTube.
    public static string[] Order(string[]? saved)
    {
        var order = Plugin.Ordered(saved, "monochrome", "arcod", "youtube").ToList();
        if (saved is null || !saved.Contains("arcod"))
        {
            order.Remove("arcod");
            order.Insert(order.IndexOf("youtube"), "arcod");
        }
        return order.ToArray();
    }
    // Ranked first, YouTube gets this long before Monochrome is asked instead; a whole song through a VPN usually takes 15-20 s.
    private static readonly TimeSpan YouTubeTurn = TimeSpan.FromSeconds(30);
    public static bool MonochromeOn => Plugin.Instance?.Configuration.MusicMonochrome != false;
    public static bool AllowLossy => Plugin.Instance?.Configuration.MusicAllowLossy != false;
    public static string ContentType(string container) => container == "m4a" ? "audio/mp4" : "audio/flac";

    // The last copy found for a song, so its details can say what a player will get before it asks.
    public static AudioTicket? Known(string trackId) => Tickets.TryGetValue<AudioTicket>(trackId, out var ticket) ? ticket : null;

    // A copy that broke while playing: the next play of this song looks elsewhere.
    public static void Failed(AudioTicket ticket)
    {
        Tickets.Remove(ticket.TrackId);
        if (ticket.Source == "youtube") Matches.Remove(ticket.TrackId);
        Failures.Set(ticket.TrackId + ":" + ticket.Source, true, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10) });
    }

    public static void Forget(string trackId) => Tickets.Remove(trackId);

    private static bool HasFailed(string trackId, string source) => Failures.TryGetValue(trackId + ":" + source, out _);

    // With only, a song already playing gets another copy from the same source (a link that expired), never a different one.
    public async Task<AudioTicket> ResolveAsync(MusicTrack track, CancellationToken ct, string? only = null)
    {
        if (only is null or "disk" && songs.Kept(track.Id) is { } container && (container == "flac" || AllowLossy))
        {
            // A lossy copy kept from an outage plays at once, and is replaced by the FLAC in the background once the
            // catalog or ARCOD sends it. A source that hangs without being marked down is asked once per song in 10
            // minutes, so no play or seek waits on it.
            if (container != "flac" && only is null && (MonochromeOn && !YouTubeFirst && health.AudioUsable || ArcodAhead) && !HasFailed(track.Id, "upgrade"))
            {
                Failures.Set(track.Id + ":upgrade", true, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10) });
                _ = Task.Run(async () =>
                {
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    try { await UpgradeAsync(track, limit.Token, playing: true); }
                    catch (Exception ex) when (ex is ProviderException or HttpRequestException or IOException or OperationCanceledException) { }
                }, CancellationToken.None);
            }
            return new AudioTicket(track.Id, "disk", container == "flac" && catalog.KnownTwin(track.Id) is { } twin ? MusicCatalog.StreamUri(twin) : Placeholder(track.Id), container);
        }
        // A copy on disk that was since evicted may come from any source, as long as the format stays the same.
        if (only == "disk") only = null;
        if (Known(track.Id) is { } known && (only is null || known.Source == only) && known.Source != "disk"
            && (known.Expires is null || known.Expires > DateTimeOffset.UtcNow.AddMinutes(10)))
            return known;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(Budget);
        var lossy = AllowLossy && YtDlp.Wanted && Searchable(track) && !HasFailed(track.Id, "youtube") && only is null or "youtube";
        if (lossy && !YtDlp.Ready) tools.Kick();
        // With no other source for the song, YouTube is asked even while it counts as down: a failure costs a few
        // seconds, skipping it costs the song.
        var catalogCanPlay = MonochromeOn && health.AudioUsable && !HasFailed(track.Id, "monochrome") && only is null or "monochrome";
        lossy = lossy && YtDlp.Ready && (youtube.Allow(DateTime.UtcNow) || !catalogCanPlay);
        var useArcod = Arcod.On && !HasFailed(track.Id, "arcod") && only is null or "arcod";
        var useCatalog = UseCatalog(only, lossy || useArcod, health.Usable, HasFailed(track.Id, "monochrome"), MonochromeOn, health.AudioLocked);
        var order = PlayOrder.Where(source => source switch { "monochrome" => useCatalog, "arcod" => useArcod, "youtube" => lossy, _ => false }).ToArray();
        if (await FirstAsync(track, order, 0, budget.Token) is { } found) return Remember(found);
        throw new ProviderException(Unplayable(MonochromeWhy(useCatalog), AllowLossy && YtDlp.Wanted ? YouTubeWhy(track) : null, Arcod.On ? ArcodWhy(track) : null));
    }

    // Monochrome gets a head start, then the remaining sources race it; its FLAC still wins whenever it answers.
    private async Task<AudioTicket?> FirstAsync(MusicTrack track, string[] order, int i, CancellationToken ct)
    {
        if (i >= order.Length || ct.IsCancellationRequested) return null;
        var last = i == order.Length - 1;
        switch (order[i])
        {
            case "youtube":
                if (last) return await YouTubeAsync(track, ct);
                using (var turn = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    turn.CancelAfter(YouTubeTurn);
                    if (await YouTubeAsync(track, turn.Token) is { } first) return first;
                }
                return await FirstAsync(track, order, i + 1, ct);
            case "arcod":
                return await arcod.FindAsync(track, ct) ?? await FirstAsync(track, order, i + 1, ct);
            default:
                var flac = MonochromeAsync(track, !last, ct);
                if (last) return await flac;
                await Task.WhenAny(flac, Task.Delay(Head, ct).ContinueWith(_ => { }, TaskScheduler.Default));
                using (var stop = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    var rest = flac.IsCompleted ? null : FirstAsync(track, order, i + 1, stop.Token);
                    if (rest is not null && await Task.WhenAny(flac, rest) == rest && !flac.IsCompleted && await rest is { } early) return early;
                    if (await flac is { } ticket)
                    {
                        stop.Cancel();
                        return ticket;
                    }
                    return await (rest ?? FirstAsync(track, order, i + 1, ct));
                }
        }
    }

    private static string ArcodWhy(MusicTrack track) => HasFailed(track.Id, "arcod") ? "its ARCOD copy stopped working a few minutes ago, so it is not tried again yet"
        : Arcod.Reason(track.Id) ?? "ARCOD did not answer in time";

    // What kept Monochrome from playing a song, in words for the person whose play failed.
    private string MonochromeWhy(bool asked) => !MonochromeOn ? "Monochrome is switched off in the StreamFin settings"
        : health.AudioLocked ? MonochromeHealth.LockedReason.TrimEnd('.')
        : !health.Usable ? "the music catalog is not answering"
        : asked ? "Monochrome could not send it" : "Monochrome could not send it a few minutes ago";

    // What kept YouTube from playing it, most specific first.
    private string YouTubeWhy(MusicTrack track) => !Searchable(track) ? "YouTube needs the song's title, artist and length, which the catalog did not send"
        : HasFailed(track.Id, "youtube") ? "its YouTube copy stopped working a few minutes ago, so it is not tried again yet"
        : YtDlp.Problem is { } problem ? "YouTube is not working on this server: " + problem.TrimEnd('.')
        : !YtDlp.Ready ? "YouTube is still being set up on this server"
        : Reasons.TryGetValue<string>(track.Id, out var reason) ? reason!
        : youtube.Status(DateTime.UtcNow) is { State: not SourceHealth.Healthy, LastError: { } error } ? "YouTube failed several times in a row (" + error.TrimEnd('.') + ")"
        : "YouTube did not answer in time";

    public static string Unplayable(string monochrome, string? youtube, string? arcod = null)
    {
        string[] reasons = [monochrome, .. arcod is null ? [] : new[] { arcod }, .. youtube is null ? [] : new[] { youtube }];
        var why = reasons.Length == 1 ? reasons[0] : string.Join(", ", reasons[..^1]) + ", and " + reasons[^1];
        return youtube is null
            ? $"This song cannot be played right now: {why}. Turning on YouTube under Music in the StreamFin settings lets songs play anyway."
            : $"This song cannot be played right now: {why}.";
    }

    private static void Remember(string trackId, string reason) =>
        Reasons.Set(trackId, reason, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(30) });

    // Whether to ask Monochrome for a song. With another source to fall back on, a Monochrome that is not healthy is skipped
    // at once, with no head start to wait out. Switched off, or locked behind its playback check, it is never asked.
    public static bool UseCatalog(string? only, bool lossy, bool usable, bool failed, bool on, bool locked = false)
        => on && !locked && only is null or "monochrome" && !(lossy && (!usable || failed));

    // A YouTube search for a well-known song, through the proxy when one is set: null when it works, otherwise why not.
    public async Task<string?> TestYouTubeAsync(CancellationToken ct)
    {
        if (!YtDlp.Wanted) return "YouTube is switched off.";
        if (!YtDlp.Ready || YtDlp.DenoFile is not { } deno)
        {
            tools.Kick();
            return YtDlp.Problem ?? "The YouTube tools are still being set up.";
        }
        try
        {
            var hits = ParseSearch(await tools.RunAsync(YtDlp.SearchArguments(deno, "Daft Punk - One More Time", 1), TimeSpan.FromSeconds(20), ct));
            youtube.Success(DateTime.UtcNow);
            return hits.Count > 0 ? null : "YouTube answered but found nothing.";
        }
        catch (ToolFailedException ex)
        {
            youtube.Failure(DateTime.UtcNow, ex.Message);
            return ex.Message;
        }
        catch (Exception ex) when (ex is ProviderException or JsonException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return ex is ProviderException ? ex.Message : "YouTube did not answer in time.";
        }
    }

    // A favourite fetched as FLAC ahead of time, or its lossy copy replaced, while Monochrome answers quickly. True once
    // that download is under way.
    public async Task<bool> PrepareAsync(MusicTrack track, CancellationToken ct)
    {
        var kept = songs.Kept(track.Id);
        if (kept == "m4a") return await UpgradeAsync(track, ct);
        if (kept is not null || !MonochromeOn || YouTubeFirst || MusicCache.Fetching(track.Id) || HasFailed(track.Id, "monochrome") || !health.AudioUsable) return false;
        if (await MonochromeAsync(track, true, ct, TimeSpan.FromSeconds(20)) is not { } flac) return false;
        songs.Warm(flac);
        return MusicCache.Fetching(track.Id);
    }

    // ARCOD is only asked while the song is being played, never ahead of time.
    public async Task<bool> UpgradeAsync(MusicTrack track, CancellationToken ct, bool playing = false)
    {
        if (songs.Kept(track.Id) != "m4a" || MusicCache.Fetching(track.Id)) return false;
        var flac = MonochromeOn && !YouTubeFirst && !HasFailed(track.Id, "monochrome") && health.AudioUsable
            ? await MonochromeAsync(track, true, ct, TimeSpan.FromSeconds(20)) : null;
        if (flac is null && playing && ArcodAhead && !HasFailed(track.Id, "arcod")) flac = await arcod.FindAsync(track, ct);
        if (flac is null) return false;
        songs.Warm(flac);
        if (!MusicCache.Fetching(track.Id)) return false;
        if (flac.Source == "arcod") logger.LogInformation("StreamFin music: {Track} is being replaced by ARCOD's FLAC in the song cache", track.Id);
        return true;
    }

    // A lossy copy kept on disk has no address of its own; this one is refused by every request policy.
    private static Uri Placeholder(string trackId) => new("file:///streamfin/" + trackId);

    private AudioTicket Remember(AudioTicket ticket)
    {
        var lifetime = ticket.Expires is { } expires ? expires - DateTimeOffset.UtcNow - TimeSpan.FromMinutes(10) : TimeSpan.FromMinutes(10);
        if (lifetime > TimeSpan.Zero)
            Tickets.Set(ticket.TrackId, ticket, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = lifetime });
        if (ticket.Source == "monochrome") health.LastTrack = ticket.Upstream;
        logger.LogInformation("StreamFin music: {Track} plays from {Source} ({Container})", ticket.TrackId, ticket.Source, ticket.Container);
        return ticket;
    }

    // With YouTube behind it, the catalog proves it can send the song before it is chosen; on its own it is
    // chosen as before, and the player waits on it as long as it takes. A song found through Deezer plays the
    // catalog's copy of the same recording, when it has one.
    private async Task<AudioTicket?> MonochromeAsync(MusicTrack track, bool fallback, CancellationToken ct, TimeSpan? limit = null)
    {
        var started = DateTime.UtcNow;
        var patience = limit ?? TimeSpan.FromSeconds(20);
        string? id;
        try { id = MusicCatalog.IsMonochrome(track.Id) ? track.Id : await catalog.TwinAsync(track, ct).WaitAsync(fallback ? patience : Timeout.InfiniteTimeSpan, ct); }
        catch (Exception ex) when (ex is ProviderException or HttpRequestException or JsonException or TimeoutException or OperationCanceledException) { return null; }
        if (id is null) return null;
        var upstream = MusicCatalog.StreamUri(id);
        var ticket = new AudioTicket(track.Id, "monochrome", upstream, "flac");
        // On its own, the catalog is chosen without a check while its songs have been starting; otherwise one byte
        // first, so a song locked behind the playback check is never handed to a player.
        if (!fallback && health.AudioConfirmed) return ticket;
        if (fallback && !health.Breaker.Allow(DateTime.UtcNow)) return null;
        var left = patience - (DateTime.UtcNow - started);
        if (left < TimeSpan.FromSeconds(1)) return fallback ? null : ticket;
        var asked = DateTime.UtcNow;
        try
        {
            using var response = await http.MediaAsync(upstream, left, ct, "bytes=0-0");
            health.Answered(response.StatusCode);
            if (response.StatusCode is HttpStatusCode.PartialContent or HttpStatusCode.OK)
            {
                health.Breaker.Success(DateTime.UtcNow, DateTime.UtcNow - asked, MonochromeProbe.AudioSlow);
                return ticket;
            }
            if (MonochromeHealth.Asks(response.StatusCode)) return null;
            if ((int)response.StatusCode >= 500) health.Breaker.Failure(DateTime.UtcNow, "audio HTTP " + (int)response.StatusCode);
            return fallback ? null : ticket;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or ProviderException or OperationCanceledException)
        {
            if (limit is null && (CatalogBreaker.IsOutage(ex, ct) || ex is OperationCanceledException)) health.Breaker.Failure(DateTime.UtcNow, "audio " + CatalogBreaker.Cause(ex));
            return fallback || ct.IsCancellationRequested ? null : ticket;
        }
    }

    private static bool Searchable(MusicTrack track) => track.Title.Length > 0 && track.Artists.Count > 0 && track.DurationMs is > 0;

    private async Task<AudioTicket?> YouTubeAsync(MusicTrack track, CancellationToken ct)
    {
        // The shared lookup runs on its own clock, so one player hanging up does not cancel it for the others.
        var search = Searching.GetOrAdd(track.Id, id => Task.Run(async () =>
        {
            using var own = new CancellationTokenSource(TimeSpan.FromSeconds(40) + Fetching(track));
            try { return await FindAsync(track, own.Token); }
            finally { Searching.TryRemove(id, out _); }
        }));
        try { return await search.WaitAsync(ct); }
        catch (OperationCanceledException) { return null; }
    }

    // A whole song through a VPN: about a second a minute of audio, with room for a slow day.
    private static TimeSpan Fetching(MusicTrack track) => TimeSpan.FromSeconds(Math.Clamp(30 + (track.DurationMs ?? 0) / 1000 / 4, 30, 150));

    private async Task<AudioTicket?> FindAsync(MusicTrack track, CancellationToken ct)
    {
        if (YtDlp.DenoFile is not { } deno) return null;
        try
        {
            if (!songs.Keeps && YtDlp.ProxySetting is not null) throw new ProviderException("The YouTube proxy needs the song cache, which is turned off in the StreamFin settings.");
            if (!Matches.TryGetValue<string>(track.Id, out var video))
            {
                var json = await tools.RunAsync(YtDlp.SearchArguments(deno, $"{track.Artists[0].Name} - {Bare(track.Title)}"), TimeSpan.FromSeconds(20), ct);
                var best = Best(ParseSearch(json), track);
                video = best?.Id ?? "";
                if (best is null) logger.LogInformation("StreamFin music: YouTube has no copy of {Track} that matches its title, artist and length", track.Id);
                Reasons.Remove(track.Id);
                // A song YouTube does not have is not searched for again for a while.
                Matches.Set(track.Id, video, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = best is null ? TimeSpan.FromMinutes(30) : TimeSpan.FromDays(1) });
            }
            if (video is not { Length: > 0 })
            {
                Remember(track.Id, "YouTube has no video that matches its title, artist and length");
                return null;
            }
            // yt-dlp keeps the song itself and it plays from disk: behind a proxy, the address it would hand over only
            // works inside its own run. Without a song cache the address is played directly, as before.
            if (songs.Keeps)
            {
                // The catalog's FLAC may have answered while YouTube was searched; then the song is not fetched twice.
                if (Known(track.Id) is { Lossless: true }) return null;
                var kept = await songs.KeepAsync(track.Id, "m4a", (part, token) => tools.RunAsync(YtDlp.DownloadArguments(deno, video, Path.GetFileName(part)), Fetching(track), token,
                    Path.GetDirectoryName(part)), ct);
                youtube.Success(DateTime.UtcNow);
                return new AudioTicket(track.Id, "youtube", Placeholder(track.Id), "m4a", track.DurationMs is > 0 ? (int)Math.Round(kept * 8.0 / track.DurationMs.Value) : 128, kept);
            }
            var output = await tools.RunAsync(YtDlp.AudioArguments(deno, video), TimeSpan.FromSeconds(25), ct);
            var url = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var upstream) || !IsAudioAddress(upstream))
                throw new ProviderException("YouTube gave an unexpected audio address.");
            youtube.Success(DateTime.UtcNow);
            var query = Query(upstream);
            long? size = long.TryParse(query.GetValueOrDefault("clen"), NumberStyles.None, CultureInfo.InvariantCulture, out var clen) && clen is > 0 and <= MusicCache.SongLimit ? clen : null;
            double? seconds = double.TryParse(query.GetValueOrDefault("dur"), NumberStyles.Float, CultureInfo.InvariantCulture, out var dur) && dur > 0 ? dur : null;
            DateTimeOffset? expires = long.TryParse(query.GetValueOrDefault("expire"), NumberStyles.None, CultureInfo.InvariantCulture, out var expire)
                ? DateTimeOffset.FromUnixTimeSeconds(Math.Min(expire, DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds())) : DateTimeOffset.UtcNow.AddHours(1);
            return new AudioTicket(track.Id, "youtube", upstream, "m4a", size is long s && seconds is double d ? (int)Math.Round(s * 8 / d / 1000) : 128, size, expires);
        }
        // Whatever goes wrong, the song is simply not on YouTube this time. Only yt-dlp itself failing counts
        // against YouTube: being busy or slow says nothing about whether it works.
        catch (Exception ex)
        {
            if (ex is ToolFailedException) youtube.Failure(DateTime.UtcNow, ex.Message);
            Remember(track.Id, ex is not ProviderException ? "YouTube did not answer in time"
                : ex.Message.StartsWith("YouTube", StringComparison.Ordinal) ? ex.Message.TrimEnd('.') : "YouTube could not fetch it: " + ex.Message.TrimEnd('.'));
            logger.LogInformation("StreamFin music: YouTube has no copy of {Track} ({Reason})", track.Id, ex is ProviderException ? ex.Message : ex.GetType().Name);
            return null;
        }
    }

    public static bool IsAudioAddress(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && uri.IdnHost.EndsWith(".googlevideo.com", StringComparison.Ordinal) && SafeHttp.Allowed(uri, true);

    private static Dictionary<string, string> Query(Uri uri)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            if (pair.Split('=', 2) is [var key, var value]) values.TryAdd(key, Uri.UnescapeDataString(value));
        return values;
    }

    public static IReadOnlyList<YouTubeHit> ParseSearch(string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
        if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
            return [];
        var hits = new List<YouTubeHit>();
        foreach (var entry in entries.EnumerateArray().Take(20))
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            string? Text(string name) => entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            double? duration = entry.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetDouble(out var seconds) ? seconds : null;
            if (Text("id") is { Length: 11 } id && Regex.IsMatch(id, "^[A-Za-z0-9_-]{11}$", RegexOptions.None, TimeSpan.FromSeconds(1)))
                hits.Add(new YouTubeHit(id, Text("title") ?? "", Text("channel") ?? Text("uploader") ?? "", duration));
        }
        return hits;
    }

    // Versions that are not the recording unless the song itself says so.
    private static readonly string[] Other = ["live", "remix", "cover", "sped up", "slowed", "nightcore", "karaoke", "instrumental", "acoustic", "8d", "reverb", "mashup", "bass boosted", "reaction", "tutorial", "lesson", "shorts"];

    // What an album adds to a song's title about its edition: " - 2011 Remaster", " - Full Length Version",
    // "(Remastered 2009)", " - Mono". YouTube's copies mostly leave it out. A version that is a different recording
    // (live, remix, acoustic, demo...) is never dropped.
    private static readonly Regex Edition = new(@"\s*(?:\s-\s+([^-]+)|[\(\[]([^\)\]]+)[\)\]])\s*\z", RegexOptions.None, TimeSpan.FromSeconds(1));
    private static readonly string[] EditionWords = ["remaster", "remastered", "mono", "stereo", "version", "full length", "single", "deluxe", "bonus", "edit", "mix", "album", "original"];

    public static string Bare(string title)
    {
        var bare = title.Trim();
        for (var i = 0; i < 3 && Edition.Match(bare) is { Success: true } found; i++)
        {
            var words = Normalize(found.Groups[1].Success ? found.Groups[1].Value : found.Groups[2].Value);
            if (!EditionWords.Any(w => Has(words, w)) || Other.Append("demo").Any(w => Has(words, w))) break;
            bare = bare[..found.Index].TrimEnd();
        }
        return bare.Length > 0 ? bare : title.Trim();
    }

    public static int? Score(YouTubeHit hit, MusicTrack track)
    {
        // Another master of the same recording (a remaster's longer fade, more silence) can run a few seconds apart:
        // the artist's own upload may be 6 s off, anyone else's 3 s.
        if (track.DurationMs is not > 0 || hit.Duration is not double duration || Math.Abs(duration - track.DurationMs.Value / 1000.0) > 6) return null;
        var off = Math.Abs(duration - track.DurationMs.Value / 1000.0);
        var title = Normalize(track.Title);
        var candidate = Normalize(hit.Title);
        var main = Normalize(Regex.Replace(Bare(track.Title), @"\s*[\(\[].*?[\)\]]", "", RegexOptions.None, TimeSpan.FromSeconds(1)));
        if (main.Length == 0 || !candidate.Contains(main, StringComparison.Ordinal)) return null;
        var artist = Normalize(track.Artists.FirstOrDefault()?.Name ?? "");
        var channel = Normalize(hit.Channel);
        var score = 0;
        // Someone else's upload of the song (a cover, a fan edit) names neither the artist nor their channel. The one
        // exception is YouTube's own album audio for releases by many artists, which sits on a shared "Release - Topic"
        // style channel: it is taken only under the song's exact title and within 2 s.
        if (artist.Length > 0 && !candidate.Contains(artist, StringComparison.Ordinal) && !channel.Contains(artist, StringComparison.Ordinal))
        {
            if (!channel.EndsWith(" topic", StringComparison.Ordinal) || candidate != title || Math.Abs(duration - track.DurationMs.Value / 1000.0) > 2) return null;
            score -= 5;
        }
        var joined = channel.Replace(" ", "");
        var own = artist.Length > 0 && (channel == artist + " topic" || channel == artist
            || joined == artist.Replace(" ", "") + "vevo" || joined == artist.Replace(" ", "") + "official");
        if (off > 3 && !own) return null;
        // YouTube's automatic "Artist - Topic" uploads are the album audio itself.
        if (channel == artist + " topic") score += 50;
        else if (own) score += 25;
        if (candidate.Contains("official audio", StringComparison.Ordinal)) score += 10;
        if (candidate.Contains("official video", StringComparison.Ordinal) || candidate.Contains("music video", StringComparison.Ordinal)) score -= 5;
        // A live, remix, acoustic or other version is another recording: it never stands in for the song, nor the
        // song for it, however official the upload.
        foreach (var word in Other)
            if (Has(candidate, word) != Has(title, word) && !Has(artist, word) && !Has(main, word)) return null;
        score -= (int)Math.Round(off * 2);
        return score;
    }

    public static bool SameVersion(string a, string b)
    {
        var (x, y) = (Normalize(a), Normalize(b));
        return Other.Append("demo").All(word => Has(x, word) == Has(y, word));
    }

    public static YouTubeHit? Best(IReadOnlyList<YouTubeHit> hits, MusicTrack track)
        => hits.Select(h => (Hit: h, Score: Score(h, track))).Where(p => p.Score is >= -10).OrderByDescending(p => p.Score).Select(p => p.Hit).FirstOrDefault();

    private static bool Has(string text, string word) => (" " + text + " ").Contains(" " + word + " ", StringComparison.Ordinal);

    public static string Normalize(string text)
    {
        var builder = new System.Text.StringBuilder(text.Length);
        foreach (var c in text.Normalize(System.Text.NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            builder.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : c == '&' ? 'n' : ' ');
        }
        return Regex.Replace(builder.ToString().Replace(" n ", " and "), @"\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(1)).Trim();
    }
}
