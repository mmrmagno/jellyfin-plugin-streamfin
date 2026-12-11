using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MediaBrowser.Common.Api;

namespace StreamFin;

public static class MusicPaths
{
    // One path segment from catalog text: no separators or control characters, no "." or "..", and short enough
    // in bytes for any file system (a name of 80 four-byte characters would pass 255).
    public static string Part(string text)
    {
        var s = Regex.Replace(text, @"[\\/:*?""<>|\x00-\x1f\x7f]", "_", RegexOptions.None, TimeSpan.FromSeconds(1)).Trim();
        if (s.Length > 80) s = s[..80];
        while (Encoding.UTF8.GetByteCount(s) > 180) s = s[..^1];
        if (s.Length > 0 && char.IsHighSurrogate(s[^1])) s = s[..^1];
        // Trimmed after shortening, which can leave a space or a dot at the end.
        s = s.TrimEnd().TrimEnd('.').TrimEnd();
        return s is "" or "." or ".." ? "_" : s;
    }

    // The configured folder, or null when saving is off or the path is not absolute.
    public static string? Root(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !Path.IsPathFullyQualified(text.Trim())) return null;
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(text.Trim()));
    }

    // A second edition of an album (clean and explicit share title and year) gets the end of its id added.
    public static string Album(string root, MusicRelease release, bool edition = false)
    {
        var artist = Part(release.Artists.FirstOrDefault()?.Name ?? "Unknown artist");
        var album = Part((release.Date is { } date ? $"{release.Title} ({date.Year})" : release.Title) + (edition ? $" [{release.Id[^Math.Min(6, release.Id.Length)..]}]" : ""));
        return Inside(root, Path.Combine(root, artist, album));
    }

    public static string Track(string albumFolder, MusicTrack track, bool discs)
        => Inside(albumFolder, Path.Combine(albumFolder, (discs ? $"{track.Disc ?? 1}-" : "") + $"{track.Number ?? 0:00} {Part(track.Title)}.flac"));

    // A folder below the library root that is a link could lead anywhere, for example a share another account can
    // write to pointing at Jellyfin's own data. The root itself may be a link the administrator chose.
    public static void RefuseLinks(string root, string path)
    {
        var relative = Path.GetRelativePath(root, Inside(root, path));
        var current = root;
        foreach (var part in relative.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            if (new FileInfo(current).LinkTarget is not null)
                throw new ProviderException("The music library folder holds a link where StreamFin saves; it will not write through it.");
        }
    }

    // Temporary files get a fresh unguessable name, so nobody can put a link there in advance.
    public static string Temporary(string path) => Path.Combine(Path.GetDirectoryName(path)!, ".streamfin-" + Guid.NewGuid().ToString("N") + ".part");

    private static string Inside(string root, string path)
    {
        var full = Path.GetFullPath(path);
        return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? full : throw new ProviderException("Unsafe music file name.");
    }
}

// Starred albums kept as FLAC files in a normal Jellyfin music library, so they play offline and in any music app.
// One album at a time, one song every 20 seconds: the catalog limits each address, and this is not urgent.
public sealed class MusicSaver(SafeHttp http, MusicCatalog catalog, MusicLibraryStore store, MusicCache songs, ILibraryManager library,
    IUserDataManager userData, IUserManager users, ILogger<MusicSaver> logger, MonochromeHealth? health = null, Arcod? arcod = null) : BackgroundService
{
    public const string Queued = "queued", Saving = "saving", Saved = "saved", Failed = "failed";
    private static readonly TimeSpan Pace = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Busy = TimeSpan.FromMinutes(5);
    private const int BusyLimit = 6;
    // One user starring a whole discography must not hold everyone else up for weeks, or fill the disk.
    public const int QueueLimit = 200;
    private const long MinimumFree = 5L * 1024 * 1024 * 1024;
    private const string Marker = ".streamfin-release";
    private sealed class DiskFullException() : ProviderException("The music library disk is nearly full, so saving is paused. It carries on once there is space.");
    private int turn;
    private readonly SemaphoreSlim wake = new(0, int.MaxValue);
    private DateTime lastFetch;

    public static string? Folder => MusicPaths.Root(Plugin.Instance?.Configuration.MusicLibraryFolder);
    public const string NotWritable = "Jellyfin cannot write to the music library folder. If Jellyfin runs in a container, the folder may be mounted read-only.";

    // Whether Jellyfin can make the folder and write a file in it.
    public static bool Writable(string folder)
    {
        var probe = Path.Combine(folder, ".streamfin-write-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
    public static bool Enabled => MusicChannel.IsAvailable && Folder is not null;

    public async Task QueueAsync(Guid user, MusicRelease release, CancellationToken ct)
    {
        if (!Enabled) return;
        await store.UpdateAsync(user, l =>
        {
            var known = l.Saves.FindIndex(s => s.ReleaseId == release.Id);
            if (known >= 0 && l.Saves[known].State is Queued or Saving or Saved) return;
            if (known >= 0) l.Saves.RemoveAt(known);
            var full = l.Saves.Count(s => s.State is Queued or Saving) >= QueueLimit;
            l.Saves.Insert(0, new MusicSave(release.Id, release.Title, string.Join(", ", release.Artists.Select(a => a.Name)), full ? Failed : Queued, 0,
                release.TrackCount ?? release.Tracks.Count, full ? $"{QueueLimit} albums are already waiting. Star this one again once they are saved." : null, DateTime.UtcNow));
        }, ct);
        wake.Release();
    }

    // Unstarring stops a save that has not finished. Files already written stay; they are the user's now, and
    // starring the album again only fetches what is missing.
    public Task CancelAsync(Guid user, IReadOnlyCollection<string> releases, CancellationToken ct) => releases.Count == 0 ? Task.CompletedTask
        : store.UpdateAsync(user, l => l.Saves.RemoveAll(s => releases.Contains(s.ReleaseId)), ct);

    public async Task<int> QueueStarredAsync(CancellationToken ct)
    {
        var count = 0;
        foreach (var user in Users())
            foreach (var star in (await store.ReadAsync(user, ct)).StarredAlbums)
            {
                await QueueAsync(user, star.Release, ct);
                count++;
            }
        return count;
    }

    public static IEnumerable<Guid> Users() => (Plugin.Instance?.Configuration.AllowedUserIds ?? []).Select(id => Guid.TryParse(id, out var g) ? g : Guid.Empty)
        .Where(Plugin.Allows).Distinct();

    public override Task StartAsync(CancellationToken ct)
    {
        userData.UserDataSaved += OnUserDataSaved;
        return base.StartAsync(ct);
    }

    public override Task StopAsync(CancellationToken ct)
    {
        userData.UserDataSaved -= OnUserDataSaved;
        return base.StopAsync(ct);
    }

    // A star from a Subsonic app shows as a heart on the album in Jellyfin too. The handler below sees the
    // change, finds the store already matches, and does nothing more.
    // Jellyfin keys channel items by external ID, so an album has one item per place it was listed: search, Starred,
    // and the page of each of its artists.
    public async Task MirrorAsync(Guid user, IReadOnlyCollection<string> releases, bool favourite, CancellationToken ct)
    {
        if (releases.Count == 0 || users.GetUserById(user) is not { } account) return;
        foreach (var id in releases)
        {
            IEnumerable<string> scopes = ["search", "starred"];
            try { scopes = scopes.Concat((await catalog.ReleaseAsync(id, ct)).Artists.Select(a => a.Id)); }
            catch (Exception ex) when (ex is ProviderException or HttpRequestException or System.Text.Json.JsonException) { }
            foreach (var item in scopes.Select(scope => library.GetItemById(library.GetNewItemId($"album/{scope}/{id}{MusicChannel.ChannelName}16", typeof(MediaBrowser.Controller.Entities.Audio.MusicAlbum)))).OfType<BaseItem>())
            {
                var data = userData.GetUserData(account, item);
                if (data is null || data.IsFavorite == favourite) continue;
                data.IsFavorite = favourite;
                userData.SaveUserData(account, item, data, UserDataSaveReason.UpdateUserRating, ct);
            }
        }
    }

    // A heart on a song is the same as a track star in a Subsonic app. Setting a state that is already stored does nothing,
    // so the Subsonic star that Jellyfin mirrors back does not loop.
    private async Task StarTrackAsync(Guid user, string releaseId, string trackId, bool favourite)
    {
        try
        {
            var starred = (await store.ReadAsync(user, default)).StarredTracks.Any(s => s.Track.Id == trackId);
            if (favourite == starred) return;
            if (!favourite)
            {
                await store.UpdateAsync(user, l => l.StarredTracks.RemoveAll(s => s.Track.Id == trackId), default);
                return;
            }
            var release = await catalog.ReleaseAsync(releaseId, default);
            var track = release.Tracks.FirstOrDefault(t => t.Id == trackId) ?? throw new ProviderException("Song not in its album.");
            await store.UpdateAsync(user, l =>
            {
                l.StarredTracks.RemoveAll(s => s.Track.Id == trackId);
                l.StarredTracks.Insert(0, new MusicPlay(track, release.Title, DateTime.UtcNow));
            }, default);
        }
        catch (Exception ex) when (ex is ProviderException or HttpRequestException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException or TaskCanceledException)
        {
            logger.LogWarning("StreamFin could not star a song from a favourite ({ErrorType})", ex.GetType().Name);
        }
    }

    // A heart on a channel album in Jellyfin is the same as a star in a Subsonic app.
    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        if (e.SaveReason is not (UserDataSaveReason.UpdateUserRating or UserDataSaveReason.UpdateUserData) || e.Item is not { } item || e.UserData is not { } data
            || item.ChannelId != library.GetNewItemId("Channel " + MusicChannel.ChannelName, typeof(Channel))
            || !Plugin.Allows(e.UserId)) return;
        var (user, favourite) = (e.UserId, data.IsFavorite);
        if (item.ExternalId?.Split('/') is ["track", _, var trackRelease, var trackId] && MusicCatalog.IsId(trackRelease) && trackId.Length > 0)
        {
            _ = Task.Run(() => StarTrackAsync(user, trackRelease, trackId, favourite));
            return;
        }
        if (item.ExternalId?.Split('/') is not ["album", _, var releaseId] || !MusicCatalog.IsId(releaseId)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var starred = (await store.ReadAsync(user, default)).StarredAlbums.Any(s => s.Release.Id == releaseId);
                if (favourite == starred) return;
                if (!favourite)
                {
                    await store.UpdateAsync(user, l => l.StarredAlbums.RemoveAll(s => s.Release.Id == releaseId), default);
                    await CancelAsync(user, [releaseId], default);
                    return;
                }
                var release = await catalog.ReleaseAsync(releaseId, default);
                await store.UpdateAsync(user, l => l.StarredAlbums.Insert(0, new MusicStarredAlbum(release with { Tracks = [] }, DateTime.UtcNow)), default);
                await QueueAsync(user, release, default);
            }
            catch (Exception ex) when (ex is ProviderException or HttpRequestException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException or TaskCanceledException)
            {
                logger.LogWarning("StreamFin could not star an album from a favourite ({ErrorType})", ex.GetType().Name);
            }
        });
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        // Saves interrupted by a restart pick up where they were; finished files are skipped.
        var scan = false;
        while (!stop.IsCancellationRequested)
        {
            (Guid User, MusicSave Save)? next = null;
            // An exception leaving a background service stops Jellyfin itself, so none may.
            try
            {
                // Each album shows up as soon as it is saved; a scan already running means another one after it.
                if (scan) scan = !Scan();
                if (!MonochromeUsable && !ArcodUsable)
                {
                    await wake.WaitAsync(TimeSpan.FromMinutes(5), stop);
                    continue;
                }
                if ((next = await NextAsync(stop)) is not var (user, save))
                {
                    await wake.WaitAsync(scan ? TimeSpan.FromMinutes(2) : TimeSpan.FromMinutes(30), stop);
                    continue;
                }
                scan |= await SaveAsync(user, save, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (DiskFullException ex) when (next is var (user, save))
            {
                logger.LogWarning("StreamFin music library: the disk is nearly full, saving paused");
                try { await SetAsync(user, save.ReleaseId, s => s with { State = Queued, Note = ex.Message }); } catch (Exception) { }
                await wake.WaitAsync(TimeSpan.FromMinutes(30), stop).ContinueWith(_ => { }, TaskScheduler.Default);
            }
            catch (Exception ex)
            {
                logger.LogWarning("StreamFin could not save an album to the music library ({ErrorType})", ex.GetType().Name);
                if (next is not var (user, save)) { await Task.Delay(TimeSpan.FromMinutes(1), stop).ContinueWith(_ => { }, TaskScheduler.Default); continue; }
                try { await SetAsync(user, save.ReleaseId, s => s with { State = Failed, Note = ex is ProviderException ? ex.Message : "Saving failed. Star the album again to retry." }); }
                catch (Exception) { await Task.Delay(TimeSpan.FromMinutes(1), stop).ContinueWith(_ => { }, TaskScheduler.Default); }
            }
        }
    }

    private async Task<(Guid, MusicSave)?> NextAsync(CancellationToken ct)
    {
        if (!Enabled) return null;
        // Users take turns, one album each.
        var users = Users().ToArray();
        for (var i = 0; i < users.Length; i++)
        {
            var user = users[(turn + i) % users.Length];
            if ((await store.ReadAsync(user, ct)).Saves.Where(s => s.State is Queued or Saving).MinBy(s => s.Queued) is not { } save) continue;
            turn = (turn + i + 1) % users.Length;
            return (user, save);
        }
        return null;
    }

    private Task SetAsync(Guid user, string releaseId, Func<MusicSave, MusicSave> change) => store.UpdateAsync(user, l =>
    {
        var index = l.Saves.FindIndex(s => s.ReleaseId == releaseId);
        if (index >= 0) l.Saves[index] = change(l.Saves[index]);
    }, default);

    private async Task<bool> Wanted(Guid user, string releaseId, CancellationToken ct) => Enabled && Plugin.Allows(user)
        && (await store.ReadAsync(user, ct)).Saves.Any(s => s.ReleaseId == releaseId && s.State is Queued or Saving);

    private async Task<bool> SaveAsync(Guid user, MusicSave save, CancellationToken ct)
    {
        var root = Folder ?? throw new ProviderException("No music library folder is set.");
        if (!Writable(root)) throw new ProviderException(NotWritable + " Fix that, then press \"Save every starred album now\".");
        var release = await catalog.ReleaseAsync(save.ReleaseId, ct);
        if (release.Tracks.Count == 0) throw new ProviderException("The catalog lists no tracks for this album.");
        // The folder notes which release filled it, so another edition of the same album gets its own.
        var folder = MusicPaths.Album(root, release);
        var owner = Path.Combine(folder, Marker);
        if (File.Exists(owner) && (await File.ReadAllTextAsync(owner, ct)).Trim() != release.Id) folder = MusicPaths.Album(root, release, edition: true);
        MusicPaths.RefuseLinks(root, folder);
        Directory.CreateDirectory(folder);
        MusicPaths.RefuseLinks(root, folder);
        // Temporary files left by a crash or a restart mid-song.
        foreach (var stale in Directory.EnumerateFiles(folder, ".streamfin-*.part*").Where(f => File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-1)))
            Discard(stale);
        if (!File.Exists(owner = Path.Combine(folder, Marker)) && new FileInfo(owner).LinkTarget is null)
            try
            {
                await using var marker = new FileStream(owner, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await marker.WriteAsync(System.Text.Encoding.UTF8.GetBytes(release.Id), ct);
            }
            // Another save of this album made it a moment ago.
            catch (IOException) when (File.Exists(owner)) { }
        await SetAsync(user, save.ReleaseId, s => s with { State = Saving, Total = release.Tracks.Count, Title = release.Title });
        await CoverAsync(release, folder, ct);
        var discs = release.Tracks.Select(t => t.Disc ?? 1).Distinct().Count() > 1;
        var done = 0;
        foreach (var track in release.Tracks)
        {
            if (!await Wanted(user, save.ReleaseId, ct)) return done > 0;
            var path = MusicPaths.Track(folder, track, discs);
            var drive = new DriveInfo(folder);
            if (drive.AvailableFreeSpace < Math.Clamp(drive.TotalSize / 20, MinimumFree, 10 * MinimumFree)) throw new DiskFullException();
            // The recording that plays is the one kept: with "prefer explicit", a clean edit's explicit original.
            if (!File.Exists(path))
                await SongAsync(MusicCatalog.PreferExplicit ? await catalog.ExplicitAsync(track, ct) : track, path, MusicTags.For(release, track), ct);
            done++;
            await SetAsync(user, save.ReleaseId, s => s with { Saved = done });
        }
        await SetAsync(user, save.ReleaseId, s => s with { State = Saved, Note = null, Finished = DateTime.UtcNow });
        logger.LogInformation("StreamFin saved album {Release} to the music library", save.ReleaseId);
        return true;
    }

    private static readonly Dictionary<string, byte[]> Images = new()
    {
        [".jpg"] = [0xff, 0xd8], [".png"] = [0x89, 0x50, 0x4e, 0x47], [".webp"] = "RIFF"u8.ToArray()
    };

    // The cover a saved album keeps beside its songs, so apps show it without asking the catalog. Only a folder whose
    // marker names this very release counts: another edition's cover may differ.
    public static string? SavedCover(MusicRelease release)
    {
        if (Folder is not { } root) return null;
        foreach (var folder in new[] { MusicPaths.Album(root, release), MusicPaths.Album(root, release, edition: true) })
            try
            {
                var marker = Path.Combine(folder, Marker);
                if (!File.Exists(marker) || new FileInfo(marker).Length > 64 || File.ReadAllText(marker).Trim() != release.Id) continue;
                foreach (var extension in Images.Keys)
                    if (Path.Combine(folder, "cover" + extension) is var path && File.Exists(path)) return path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private async Task CoverAsync(MusicRelease release, string folder, CancellationToken ct)
    {
        if (release.Artwork is not { } artwork || Path.GetExtension(new Uri(artwork).AbsolutePath) is not { } extension
            || !Images.TryGetValue(extension, out var magic)) return;
        var path = Path.Combine(folder, "cover" + extension);
        if (File.Exists(path)) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(1));
        var part = MusicPaths.Temporary(path);
        try
        {
            using var response = await http.OpenAsync(new Uri(artwork), false, timeout.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > 20 * 1024 * 1024) return;
            if (await WriteAsync(response, part, 20 * 1024 * 1024, magic, timeout.Token) && !File.Exists(path)) File.Move(part, path, overwrite: false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or ProviderException or OperationCanceledException && !ct.IsCancellationRequested) { }
        finally { Discard(part); }
    }

    private bool MonochromeUsable => MusicAudio.MonochromeOn && health?.AudioLocked != true;
    private bool ArcodUsable => Arcod.On && arcod is not null;

    private async Task SongAsync(MusicTrack track, string path, IReadOnlyList<(string Key, string Value)> tags, CancellationToken ct)
    {
        var part = MusicPaths.Temporary(path);
        try
        {
            if (!await CachedAsync(track.Id, part, ct))
            {
                var upstream = await UpstreamAsync(track, ct);
                try { await FetchAsync(upstream, part, ct); }
                // Monochrome locked its audio partway through the album.
                catch (ProviderException) when (MusicCatalog.IsStream(upstream) && !MonochromeUsable && ArcodUsable)
                {
                    await FetchAsync(await UpstreamAsync(track, ct), part, ct);
                }
            }
            await RetagAsync(part, tags, ct);
            // Never replace a file that is already there, whoever put it there.
            if (!File.Exists(path)) File.Move(part, path, overwrite: false);
        }
        finally { Discard(part); }
    }

    // Deezer has no audio: a song found there is saved from Monochrome's or ARCOD's copy of the same recording.
    private async Task<Uri> UpstreamAsync(MusicTrack track, CancellationToken ct)
    {
        if (MonochromeUsable && await catalog.TwinAsync(track, ct) is { } twin) return MusicCatalog.StreamUri(twin);
        if (ArcodUsable && await arcod!.FindAsync(track, ct) is { } ticket) return ticket.Upstream;
        throw new ProviderException("No source has a lossless copy of " + track.Title + ".");
    }

    private async Task<bool> CachedAsync(string trackId, string part, CancellationToken ct)
    {
        await using var cached = songs.OpenComplete(trackId, "flac");
        if (cached is null) return false;
        await using var file = NewFile(part);
        await cached.CopyToAsync(file, ct);
        return true;
    }

    private async Task FetchAsync(Uri upstream, string part, CancellationToken ct)
    {
        // The catalog often drops a long download partway; each attempt carries on from the byte it reached, and
        // only attempts that get nowhere count against the limit.
        long size = 0;
        for (int busy = 0, broken = 0; ; )
        {
            var wait = lastFetch + Pace - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
            lastFetch = DateTime.UtcNow;
            var from = size > 0 && File.Exists(part) ? new FileInfo(part).Length : 0;
            // A connection that stalls must not hold every user's queue until Jellyfin restarts.
            using var song = CancellationTokenSource.CreateLinkedTokenSource(ct);
            song.CancelAfter(TimeSpan.FromMinutes(20));
            try
            {
                using var response = await http.OpenAsync(upstream, true, song.Token, from > 0 ? $"bytes={from}-" : null);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    if (++busy >= BusyLimit) throw new ProviderException("The music catalog kept refusing downloads. Star the album again later to retry.");
                    logger.LogInformation("StreamFin music library: the catalog is busy, waiting {Minutes} minutes", Busy.TotalMinutes);
                    await Task.Delay(Busy, ct);
                    continue;
                }
                if (MusicCatalog.IsStream(upstream))
                {
                    health?.Answered(response.StatusCode);
                    if (MonochromeHealth.Asks(response.StatusCode)) throw new ProviderException(MonochromeHealth.LockedReason);
                }
                if ((int)response.StatusCode >= 500) throw new HttpRequestException("The catalog answered " + (int)response.StatusCode);
                if (from == 0)
                {
                    if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength is not long length || length is <= 0 or > MusicCache.SongLimit)
                        throw new ProviderException($"The catalog answered HTTP {(int)response.StatusCode} for a song of this album.");
                    size = length;
                }
                else if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange is not { } range
                    || range.From != from || range.Length != size)
                {
                    // The catalog did not continue where the file stopped; start the song again.
                    size = 0;
                    throw new IOException("The catalog did not resume the song.");
                }
                await AppendAsync(response, part, from, size, song.Token);
                if (new FileInfo(part).Length == size && await StartsWithAsync(part, "fLaC"u8.ToArray(), ct)) return;
                size = 0;
                throw new IOException("A song arrived damaged.");
            }
            // Dropped and stalled downloads, and catalog hiccups, are tried again a little later.
            catch (Exception ex) when (ex is HttpRequestException or IOException || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                var progressed = size > 0 && File.Exists(part) && new FileInfo(part).Length > from;
                if (progressed) broken = 0;
                else if (++broken >= 3) throw;
                logger.LogInformation("StreamFin music library: a download broke off ({ErrorType}), {Action}", ex.GetType().Name, progressed ? "resuming" : "trying again");
                await Task.Delay(progressed ? TimeSpan.FromSeconds(5) : TimeSpan.FromMinutes(1), ct);
            }
        }
    }

    private static async Task AppendAsync(HttpResponseMessage response, string part, long from, long size, CancellationToken ct)
    {
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        if (from > 0 && new FileInfo(part).LinkTarget is not null) throw new IOException("The partial song was replaced by a link.");
        await using var file = from > 0 ? new FileStream(part, FileMode.Append, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true) : NewFile(part);
        var buffer = new byte[1 << 16];
        for (var written = from; ; )
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            idle.CancelAfter(TimeSpan.FromSeconds(60));
            var read = await input.ReadAsync(buffer, idle.Token);
            if (read == 0) return;
            if ((written += read) > size) throw new IOException("The catalog sent more than the song's size.");
            await file.WriteAsync(buffer.AsMemory(0, read), ct);
        }
    }

    private static async Task<bool> StartsWithAsync(string path, byte[] magic, CancellationToken ct)
    {
        var head = new byte[magic.Length];
        await using var check = new FileStream(path, FileMode.Open, FileAccess.Read);
        return await check.ReadAsync(head, ct) == head.Length && head.AsSpan().SequenceEqual(magic);
    }

    // The metadata is at the start and small; the new header is written, then the audio copied after it unchanged.
    private static async Task RetagAsync(string part, IReadOnlyList<(string Key, string Value)> tags, CancellationToken ct)
    {
        await using (var file = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true))
        {
            var head = new byte[(int)Math.Min(file.Length, 16 * 1024 * 1024)];
            await file.ReadExactlyAsync(head, ct);
            var audio = MusicGain.AudioStart(head) ?? throw new ProviderException("A song of this album is not a FLAC file.");
            var header = MusicTags.Retag(head, tags) ?? throw new ProviderException("A song of this album has metadata StreamFin cannot rewrite.");
            var tagged = part + ".tag";
            try
            {
                await using (var output = NewFile(tagged))
                {
                    await output.WriteAsync(header, ct);
                    file.Position = audio;
                    await file.CopyToAsync(output, ct);
                }
                File.Move(tagged, part, overwrite: true);
            }
            finally { Discard(tagged); }
        }
    }

    // Moved into place only when whole, so the library never scans half a file.
    // The cover: written whole or not at all, and only when it is the image it claims to be.
    private static async Task<bool> WriteAsync(HttpResponseMessage response, string part, long limit, byte[] magic, CancellationToken ct)
    {
        try { await AppendAsync(response, part, 0, limit, ct); }
        catch (IOException) { return false; }
        return await StartsWithAsync(part, magic, ct);
    }

    // A new file, never through whatever (a link included) sits at that name: the old entry goes, then O_EXCL creates.
    private static FileStream NewFile(string path)
    {
        Discard(path);
        return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
    }

    private static void Discard(string part)
    {
        try { File.Delete(part); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // The libraries whose folders hold the save folder; empty means Jellyfin will not see the files.
    public IReadOnlyList<string> Libraries() => Folder is not { } root ? [] : library.GetVirtualFolders()
        .Where(v => v.Locations.Any(l => MusicPaths.Root(l) is { } location && (root == location || root.StartsWith(location + Path.DirectorySeparatorChar, StringComparison.Ordinal))))
        .Select(v => v.Name).ToArray();

    // False when a scan is already running, so the caller asks again afterwards.
    private bool Scan()
    {
        if (Libraries().Count == 0) return true;
        if (library.IsScanRunning) return false;
        library.QueueLibraryScan();
        return true;
    }

    public override void Dispose()
    {
        wake.Dispose();
        base.Dispose();
    }
}

public sealed record MusicSaveStatus(string User, string Album, string Artist, string State, int Saved, int Total, string? Note);
public sealed record MusicSavesResponse(string? Folder, bool Writable, IReadOnlyList<string> Libraries, IReadOnlyList<MusicSaveStatus> Saves);

[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("StreamFin/MusicSaves")]
public sealed class MusicSavesController(MusicSaver saver, MusicLibraryStore store, MediaBrowser.Controller.Library.IUserManager users) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<MusicSavesResponse>> Get(CancellationToken ct)
    {
        var saves = new List<MusicSaveStatus>();
        foreach (var id in (Plugin.Instance?.Configuration.AllowedUserIds ?? []).Select(v => Guid.TryParse(v, out var g) ? g : Guid.Empty).Where(Plugin.Allows).Distinct())
        {
            var name = users.GetUserById(id)?.Username ?? id.ToString("N");
            saves.AddRange((await store.ReadAsync(id, ct)).Saves.OrderByDescending(s => s.Queued).Take(50)
                .Select(s => new MusicSaveStatus(name, s.Title, s.Artist, s.State, s.Saved, s.Total, s.Note)));
        }
        return Ok(new MusicSavesResponse(MusicSaver.Folder, MusicSaver.Folder is { } folder && MusicSaver.Writable(folder), saver.Libraries(), saves));
    }

    [HttpPost("QueueStarred")]
    public async Task<ActionResult<int>> QueueStarred(CancellationToken ct) => MusicSaver.Enabled ? Ok(await saver.QueueStarredAsync(ct)) : Ok(0);
}
