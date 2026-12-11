using Microsoft.Extensions.Caching.Memory;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace StreamFin;

// Item IDs: artist/<id>, top/<artist>, radio/<artist>, album/<scope>/<release>, track/<scope>/<release>/<track>.
// Jellyfin keys channel items by external ID, so the scope (where a listing found the item) keeps
// an album shared by two artists, or a track both searched and played, from moving between folders.
public sealed class MusicChannel(MusicCatalog catalog, MusicAudio sources, MusicPrefetch prefetch, MusicRadio radio, MusicLibraryStore store, StreamRelay relay, IHttpContextAccessor contexts,
    IAuthorizationContext authorization, ILibraryManager library, ILogger<MusicChannel> logger)
    : IChannel, IHasCacheKey, IRequiresMediaInfoCallback
{
    public const string ChannelName = "Music";
    public static bool IsAvailable => Plugin.Instance?.Configuration is { Enabled: true, MusicEnabled: true } && MusicCatalog.Api is not null;
    public string Name => ChannelName;
    public string Description => "StreamFin · Browse the charts or search artists and albums, and stream them in lossless FLAC.";
    public string DataVersion => "streamfin-music-2-" + MusicCatalog.Fallback + "-" + IsAvailable + "-" + (Plugin.Instance?.Configuration.CacheRevision ?? 0);
    public string HomePageUrl => "https://github.com/mmrmagno/jellyfin-plugin-streamfin";
    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;
    public bool IsEnabledFor(string userId) => IsAvailable && Guid.TryParse(userId, out var id) && Plugin.Allows(id);
    // The play count is part of the key so Recently played does not wait for the catalog cache to expire.
    public string GetCacheKey(string? userId) => $"{userId}-{(Guid.TryParse(userId, out var user) ? store.Version(user) : 0)}-"
        + DateTime.UtcNow.Ticks / TimeSpan.FromMinutes(Math.Clamp(Plugin.Instance?.Configuration.MetadataCacheMinutes ?? 60, 1, 1440)).Ticks;
    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        MediaTypes = [ChannelMediaType.Audio], ContentTypes = [ChannelMediaContentType.Song],
        AutoRefreshLevels = 0, SupportsContentDownloading = false
    };
    public IEnumerable<ImageType> GetSupportedChannelImages() => [ImageType.Primary];
    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken ct) => Task.FromResult(new DynamicImageResponse
    {
        HasImage = type == ImageType.Primary, Format = ImageFormat.Png,
        Stream = typeof(MusicChannel).Assembly.GetManifestResourceStream("StreamFin.Assets.music.png")
    });

    private static ChannelItemInfo Folder(string id, string name, string? overview = null) => new()
    {
        Id = id, Name = name, Type = ChannelItemType.Folder, FolderType = ChannelFolderType.Container,
        Overview = overview ?? "", Tags = ["StreamFin"]
    };
    private static ChannelItemResult Result(IEnumerable<ChannelItemInfo> items)
    {
        var array = items.ToArray();
        return new() { Items = array, TotalRecordCount = array.Length };
    }
    private static string? Cover(string? address) => address is null ? null : MusicCatalog.CurrentArtwork(address) ?? address;
    private static string Kind(string type) => type switch { "SINGLE" => "Single", "EP" => "EP", "COMPILATION" => "Compilation", _ => "Album" };

    // Jellyfin keeps one item per ID and moves it to whichever folder listed it last, so an artist in the charts
    // gets its own ID (and its albums, top tracks and radio their own scope) apart from the same artist in Search
    // results: dropping off the chart must not delete what a search found.
    private const string Chart = "chart-";
    private static string Unscoped(string id) => id.StartsWith(Chart, StringComparison.Ordinal) ? id[Chart.Length..] : id;

    public static ChannelItemInfo Artist(MusicArtistPage artist) => Artist(artist, "");
    private static ChannelItemInfo Artist(MusicArtistPage artist, string scope) => new()
    {
        Id = scope.Length == 0 ? $"artist/{artist.Id}" : $"{scope}artist/{artist.Id}", Name = artist.Name, Type = ChannelItemType.Folder, FolderType = ChannelFolderType.MusicArtist,
        ImageUrl = artist.Image, Overview = artist.Bio, Tags = ["StreamFin"],
        ProviderIds = new Dictionary<string, string> { ["Custom"] = $"streamfin-artist-{artist.Id}" }
    };

    public static ChannelItemInfo Album(MusicRelease release, string scope) => new()
    {
        Id = $"album/{scope}/{release.Id}", Name = release.Title, Type = ChannelItemType.Folder, FolderType = ChannelFolderType.MusicAlbum,
        ImageUrl = Cover(release.Artwork), ProductionYear = release.Date?.Year, PremiereDate = release.Date,
        Overview = string.Join(" · ", new[] { Kind(release.Type), release.Label }.OfType<string>()),
        Artists = release.Artists.Select(a => a.Name).ToList(), AlbumArtists = release.Artists.Select(a => a.Name).ToList(),
        Tags = ["StreamFin"], ProviderIds = new Dictionary<string, string> { ["Custom"] = $"streamfin-album-{release.Id}" }
    };

    public static ChannelItemInfo Track(MusicTrack track, string scope, IReadOnlyList<MusicArtistRef>? albumArtists = null) => new()
    {
        Id = $"track/{scope}/{track.ReleaseId}/{track.Id}", Name = track.Title, Type = ChannelItemType.Media,
        MediaType = ChannelMediaType.Audio, ContentType = ChannelMediaContentType.Song, ImageUrl = Cover(track.Artwork),
        RunTimeTicks = track.DurationMs is > 0 ? TimeSpan.FromMilliseconds(track.DurationMs.Value).Ticks : null,
        IndexNumber = track.Number, ParentIndexNumber = track.Disc,
        Artists = track.Artists.Select(a => a.Name).ToList(), AlbumArtists = (albumArtists ?? track.Artists).Select(a => a.Name).ToList(),
        Tags = ["StreamFin"], ProviderIds = Ids(track)
    };
    // The custom ID lets favourites and play counts follow a track between listings.
    public static Dictionary<string, string> Ids(MusicTrack track)
    {
        var ids = new Dictionary<string, string> { ["Custom"] = $"streamfin-track-{track.Id}" };
        if (track.Isrc is { } isrc) ids["ISRC"] = isrc;
        return ids;
    }

    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken ct)
    {
        if (query.UserId != Guid.Empty && !Plugin.Allows(query.UserId)) throw new UnauthorizedAccessException("StreamFin is not enabled for this account.");
        if (!IsAvailable) return Result([]);
        var id = query.FolderId ?? "";
        try { return await BrowseAsync(id, query.UserId, ct); }
        catch (Exception ex) when (ex is ProviderException or HttpRequestException or System.Text.RegularExpressions.RegexMatchTimeoutException or UriFormatException or System.Text.Json.JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("StreamFin music catalog request failed ({ErrorType})", ex.GetType().Name);
            var message = ex is ProviderException ? ex.Message : "The music catalog is temporarily unavailable. Please try again later.";
            return Result([Folder(id + "/status", message, message)]);
        }
    }

    private static readonly string[] ReleaseOrder = ["ALBUM", "EP", "SINGLE", "COMPILATION"];

    private static ChannelItemInfo Described(ChannelItemInfo item, string overview) { item.Overview = overview; return item; }

    // Jellyfin keeps the description a channel folder had when it was first saved; a recap's changes with every play.
    private async Task RefreshOverviewsAsync(IEnumerable<ChannelItemInfo> listed, CancellationToken ct)
    {
        foreach (var info in listed)
            if (library.GetItemById(library.GetNewItemId(info.Id + ChannelName + "16", typeof(Folder))) is { } saved && saved.Overview != info.Overview)
            {
                saved.Overview = info.Overview;
                await saved.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct);
            }
    }

    // Counting a year reads its history file; the result is kept until the next play changes the store's version.
    private static readonly Microsoft.Extensions.Caching.Memory.MemoryCache Recaps = new(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions { SizeLimit = 200 });
    private async Task<MusicRecap> RecapAsync(Guid user, int year, CancellationToken ct)
    {
        var key = $"{user:N}/{year}/{store.Version(user)}";
        if (Recaps.TryGetValue<MusicRecap>(key, out var known)) return known!;
        var recap = await store.History.RecapAsync(user, year, ct);
        Recaps.Set(key, recap, new Microsoft.Extensions.Caching.Memory.MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(6) });
        return recap;
    }

    private async Task<ChannelItemResult> BrowseAsync(string id, Guid user, CancellationToken ct)
    {
        if (id.EndsWith("/status", StringComparison.Ordinal)) return Result([]);
        if (id.Length == 0) return Result(RootItems(MusicCatalog.Fallback));
        if (id is "popular/songs" or "popular/albums" or "popular/artists")
        {
            var popular = await catalog.PopularAsync(ct);
            IEnumerable<ChannelItemInfo> items = id switch
            {
                "popular/artists" => popular.Artists.Select(artist => Artist(artist, Chart)).Select(Ranked),
                "popular/albums" => popular.Releases.Select(release => Album(release, "popular")).Select(Ranked),
                _ => (await catalog.ExplicitTracksAsync(popular.Tracks, ct)).Select((track, index) =>
                {
                    var item = Track(track, "popular");
                    item.IndexNumber = index + 1;
                    item.ParentIndexNumber = null;
                    return item;
                })
            };
            var listed = Result(items);
            return listed.TotalRecordCount > 0 ? listed : Result([Folder(id + "/status", "The charts are not available right now. Try again later.")]);
        }
        if (id == "search")
        {
            var parent = library.GetNewItemId(MusicSearch.FolderKey, typeof(Folder));
            return Result(library.GetItemList(new InternalItemsQuery { ParentId = parent, Recursive = false }).Select(Restore).OfType<ChannelItemInfo>());
        }
        if (id == "starred")
        {
            if (user == Guid.Empty) return Result([]);
            var starred = await store.ReadAsync(user, ct);
            return Result(starred.StarredAlbums.OrderByDescending(a => a.At).Select(a => Album(a.Release, "starred"))
                .Concat(starred.StarredTracks.OrderByDescending(t => t.At).Select(t => Track(t.Track, "starred"))));
        }
        if (id == "recent")
        {
            if (user == Guid.Empty) return Result([]);
            return Result(MusicLibraryStore.Recent(await store.ReadAsync(user, ct), 100).Select(play => Track(play.Track, "recent")));
        }
        var parts = id.Split('/');
        if (id == "playlists" || parts is ["playlist", _])
        {
            if (user == Guid.Empty) return Result([]);
            var playlists = (await store.ReadAsync(user, ct)).Playlists;
            if (id == "playlists")
                return Result(playlists.OrderByDescending(p => p.Changed).Select(p => Folder("playlist/" + p.Id.ToString("N"), p.Name,
                    string.Join(" · ", new[] { $"{p.Entries.Count} songs", p.Comment }.Where(t => t.Length > 0)))));
            if (!Guid.TryParseExact(parts[1], "N", out var playlistId) || playlists.FirstOrDefault(p => p.Id == playlistId) is not { } playlist) return Result([]);
            return Result(playlist.Entries.Where(e => e.Track.Title.Length > 0).Select((entry, index) => Ranked(Track(entry.Track, "playlist"), index)));
        }
        if (id == "recap" || parts is ["recap", _] or ["recap", _, _])
        {
            if (user == Guid.Empty) return Result([]);
            if (id == "recap")
            {
                var years = store.History.Years(user).Append(DateTime.UtcNow.Year).Distinct().OrderDescending();
                var shown = new List<ChannelItemInfo>();
                foreach (var y in years) shown.Add(Folder($"recap/{y}", $"Your {y}", (await RecapAsync(user, y, ct)).Summary));
                await RefreshOverviewsAsync(shown, ct);
                return Result(shown);
            }
            if (!int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var year) || year is < 2000 or > 2999) return Result([]);
            var recap = await RecapAsync(user, year, ct);
            if (parts.Length == 2)
            {
                ChannelItemInfo[] inside = recap.Plays == 0 ? [Folder($"recap/{year}/status", recap.Summary, recap.Summary)] :
                [
                    Folder($"recap/{year}/songs", "Top songs", recap.Summary),
                    Folder($"recap/{year}/artists", "Top artists", $"The {MusicRecap.Count(recap.TopArtists.Count, "artist")} you played most in {year}."),
                    Folder($"recap/{year}/albums", "Top albums", $"The {MusicRecap.Count(recap.TopAlbums.Count, "album")} you played most in {year}.")
                ];
                await RefreshOverviewsAsync(inside, ct);
                return Result(inside);
            }
            return parts[2] switch
            {
                "songs" => Result(recap.TopSongs.Select((song, index) => Ranked(Described(Track(song.Track, "recap"), $"{MusicRecap.Count(song.Plays, "play")} in {year}"), index))),
                "artists" => Result(recap.TopArtists.Select((a, index) => Ranked(Artist(new MusicArtistPage(a.Artist.Id, a.Artist.Name, null, $"{MusicRecap.Count(a.Plays, "play")} in {year}", [], [])), index))),
                "albums" => Result(recap.TopAlbums.Select((a, index) => Ranked(Described(Album(new MusicRelease(a.ReleaseId, a.Title, a.Artists, "ALBUM", null, null, a.Artwork, null, []), "recap"),
                    $"{MusicRecap.Count(a.Plays, "play")} in {year}"), index))),
                _ => Result([])
            };
        }
        if (parts is [var artistKind and ("artist" or Chart + "artist"), var artistId])
        {
            var prefix = artistKind == "artist" ? "" : Chart;
            var artist = await catalog.ArtistAsync(artistId, ct);
            var items = new List<ChannelItemInfo>();
            if (artist.TopTracks.Count > 0)
            {
                var top = Folder($"top/{prefix}{artist.Id}", "Top tracks");
                top.ImageUrl = artist.Image;
                items.Add(top);
                var mix = Folder($"radio/{prefix}{artist.Id}", "Radio", $"{artist.Name} and similar artists, mixed.");
                mix.ImageUrl = artist.Image;
                items.Add(mix);
            }
            var releases = MusicCatalog.PreferExplicit ? await catalog.WithoutCleanCopiesAsync(artist.Releases, ct) : artist.Releases;
            items.AddRange(releases.OrderBy(r => System.Array.IndexOf(ReleaseOrder, r.Type)).ThenByDescending(r => r.Date).Select(r => Album(r, prefix + artist.Id)));
            return Result(items);
        }
        if (parts is ["top", var topId])
        {
            var artist = await catalog.ArtistAsync(Unscoped(topId), ct);
            return Result((await catalog.ExplicitTracksAsync(artist.TopTracks, ct)).Select((track, index) =>
            {
                var item = Track(track, "top-" + topId);
                item.IndexNumber = index + 1;
                item.ParentIndexNumber = null;
                return item;
            }));
        }
        if (parts is ["radio", var radioId])
        {
            var mix = await radio.RadioAsync(Unscoped(radioId), 50, ct);
            if (mix.Count == 0) return Result([Folder(id + "/status", "No similar artists are known for this artist yet.")]);
            return Result(mix.Select((track, index) =>
            {
                var item = Track(track, "radio-" + radioId);
                item.IndexNumber = index + 1;
                item.ParentIndexNumber = null;
                return item;
            }));
        }
        if (parts is ["album", var scope, var releaseId] && IsScope(scope))
        {
            var release = await catalog.ReleaseAsync(releaseId, ct);
            if (user != Guid.Empty) prefetch.Opened(user, release);
            return Result(release.Tracks.Select(track => Track(track with { Artwork = track.Artwork ?? release.Artwork }, "in-" + scope, release.Artists)));
        }
        return Result([]);
    }

    private static bool IsScope(string scope) => scope is "search" or "popular" || MusicCatalog.IsId(Unscoped(scope));

    // Jellyfin lists folders by name; a number keeps the chart order.
    private static ChannelItemInfo Ranked(ChannelItemInfo item, int index)
    {
        item.IndexNumber = index + 1;
        return item;
    }

    // Popular folders come from Deezer's charts, so they are only listed while Deezer is a source.
    public static IEnumerable<ChannelItemInfo> RootItems(bool charts)
    {
        if (charts)
        {
            yield return Folder("popular/songs", "Popular songs", "What is being played most right now.");
            yield return Folder("popular/albums", "Popular albums", "The albums in the charts right now.");
            yield return Folder("popular/artists", "Popular artists", "The artists in the charts right now. Open one for albums, top tracks and radio.");
        }
        yield return Folder("search", "Search results", "Use Jellyfin's search (magnifying glass) to find artists, albums and songs online. What you find appears here.");
        yield return Folder("starred", "Starred", "Albums you mark as a favourite here, and albums and songs you star in a Subsonic app.");
        yield return Folder("recent", "Recently played");
        yield return Folder("playlists", "Playlists", "Your playlists, including ones made in a Subsonic app. To import one from Spotify, YouTube Music, Deezer or a song list, open your Jellyfin address followed by /StreamFin/Import in a browser, or paste a playlist link into Jellyfin's search.");
        yield return Folder("recap", "Your year in music", "Your most played songs, artists and albums of each year, counted from the plays StreamFin has seen.");
    }

    // Search results are library items made by MusicSearch; describe them again so Jellyfin keeps them.
    private static ChannelItemInfo? Restore(BaseItem item) => item switch
    {
        MusicArtist artist => new ChannelItemInfo
        {
            Id = artist.ExternalId, Name = artist.Name, Type = ChannelItemType.Folder, FolderType = ChannelFolderType.MusicArtist,
            Overview = artist.Overview, Tags = artist.Tags.ToList(), ProviderIds = artist.ProviderIds
        },
        MusicAlbum album => new ChannelItemInfo
        {
            Id = album.ExternalId, Name = album.Name, Type = ChannelItemType.Folder, FolderType = ChannelFolderType.MusicAlbum,
            Overview = album.Overview, ProductionYear = album.ProductionYear, PremiereDate = album.PremiereDate,
            AlbumArtists = album.AlbumArtists.ToList(), Artists = album.Artists.ToList(), Tags = album.Tags.ToList(), ProviderIds = album.ProviderIds
        },
        Audio audio => new ChannelItemInfo
        {
            Id = audio.ExternalId, Name = audio.Name, Type = ChannelItemType.Media, MediaType = ChannelMediaType.Audio,
            ContentType = ChannelMediaContentType.Song, RunTimeTicks = audio.RunTimeTicks, IndexNumber = audio.IndexNumber,
            Artists = audio.Artists.ToList(), AlbumArtists = audio.AlbumArtists.ToList(), Tags = audio.Tags.ToList(), ProviderIds = audio.ProviderIds
        },
        _ => null
    };

    private async Task<(MusicTrack, string)?> KnownAsync(Guid user, string releaseId, string trackId, CancellationToken ct)
    {
        var library = await store.ReadAsync(user, ct);
        return library.Plays.Concat(library.StarredTracks).Concat(library.Playlists.SelectMany(p => p.Entries))
            .FirstOrDefault(p => p.Track.ReleaseId == releaseId && p.Track.Id == trackId && p.Track.Title.Length > 0) is { } play ? (play.Track, play.Album) : null;
    }

    public static (string Release, string Track)? ParseTrackId(string id) => id.Split('/') is ["track", _, var release, var track]
        && MusicCatalog.IsId(release) && MusicCatalog.IsId(track) ? (release, track) : null;

    public async Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken ct)
    {
        var context = contexts.HttpContext;
        if (context is null) return [];
        var auth = await authorization.GetAuthorizationInfo(context);
        if (!auth.IsAuthenticated || !Plugin.Allows(auth.UserId) || !IsAvailable) throw new UnauthorizedAccessException("StreamFin is not enabled for this account.");
        if (ParseTrackId(id) is not var (releaseId, trackId)) throw new ProviderException("Invalid StreamFin track.");
        var user = auth.UserId;
        MusicTrack track;
        string album;
        var known = await KnownAsync(user, releaseId, trackId, ct);
        // Jellyfin's player gives up after a minute, and finding the audio may take most of it. A song this user
        // already keeps does not wait long on a slow catalog for details it has.
        using var details = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (known is not null) details.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var release = await catalog.ReleaseAsync(releaseId, details.Token);
            track = release.Tracks.FirstOrDefault(t => t.Id == trackId) ?? throw new ProviderException("This track is unavailable.");
            (track, album) = (track with { Artwork = track.Artwork ?? release.Artwork }, release.Title);
        }
        // While the catalog is out, a song this user has played, starred or listed still plays from what they keep.
        catch (Exception ex) when (ex is ProviderException or System.Text.Json.JsonException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            // Without that, the song's own address may still answer: Jellyfin then plays it instead of reporting
            // a format it cannot play, which is how an empty answer shows in its player.
            (track, album) = known ?? (new MusicTrack(trackId, "", [], releaseId, null, null, null, false, null, null), "");
        }
        // A few seconds for the explicit twin: Jellyfin's player waits on this answer before it starts.
        var recording = MusicCatalog.PreferExplicit ? await catalog.ExplicitAsync(track, ct, TimeSpan.FromSeconds(4)) : track;
        var ticket = await sources.ResolveAsync(recording, ct);
        prefetch.After(user, track);
        var via = ticket.Source == "arcod" ? " · ARCOD" : "";
        var name = ticket.Lossless ? "FLAC" + via : $"AAC {ticket.Kbps ?? 128} · YouTube";
        // A refresh after an expired link asks the same source again: the player is partway through its file.
        static ResolvedVideo Video(AudioTicket t) => new(t.Upstream, t.Lossless ? "FLAC" : "AAC", new Dictionary<string, string>(), false, Ticket: t);
        var source = await relay.MediaSourceAsync(user, Video(ticket), name,
            async token => [Video(await sources.ResolveAsync(recording, token, ticket.Source))], () => Plugin.Allows(user) && IsAvailable, ct);
        source.RunTimeTicks ??= recording.DurationMs is > 0 ? TimeSpan.FromMilliseconds(recording.DurationMs.Value).Ticks : null;
        // Most of the catalog is 16/44.1, but some masters are 24 bit up to 96 kHz; the probe knows which.
        if (ticket.Lossless && source.MediaStreams?.FirstOrDefault(s => s.Type == MediaStreamType.Audio) is { BitDepth: > 0, SampleRate: > 0 } stream)
            source.Name = $"FLAC · {stream.BitDepth} bit / {stream.SampleRate / 1000.0:0.#} kHz{via}";
        if (track.Title.Length > 0)
            try { await store.RecordPlayAsync(user, track, album, ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { logger.LogWarning("StreamFin could not save music history ({ErrorType})", ex.GetType().Name); }
        await ResumeRuntime.KeepAsync(library, id + ChannelName + "16", typeof(Audio), source.RunTimeTicks, ct);
        return [source];
    }
}
