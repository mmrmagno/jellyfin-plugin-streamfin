using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace StreamFin;

// Songs kept on the server's disk. The first time a song is asked for, it is fetched whole in the background (one
// catalog request instead of one per skip) while the player is served from the catalog as before. Once the part a
// player wants is on disk, every range, skip and replay comes from the file. The least recently played songs make
// room for new ones. Files are named by the song's validated id, with an extension for what they hold: FLAC from
// the catalog, or AAC in MP4 from YouTube.
public sealed class MusicCache(SafeHttp http, ILogger<MusicCache> logger)
{
    public const long SongLimit = 400L * 1024 * 1024;
    private const int Downloads = 2;
    // A request this far past what has been fetched goes to the catalog instead of waiting.
    private const long Ahead = 2 * 1024 * 1024;

    private sealed class Entry
    {
        public required string Path { get; init; }
        public required string Container { get; init; }
        public long Size;
        public long Written;
        public volatile bool Complete;
        public DateTime Used;
        public CancellationTokenSource? Stop;
        // The lossy copy this FLAC download takes over from; it keeps serving until the FLAC is whole.
        public Entry? Replaces { get; init; }
    }

    private static readonly ConcurrentDictionary<string, Entry> Entries = new();
    private static readonly object Gate = new();
    private static string? scanned;
    // After the catalog says "too many requests", new downloads wait instead of adding to it.
    private static DateTime coolUntil;
    // Favourites kept ready: they make room only after every other song has.
    private static IReadOnlySet<string> favoured = new HashSet<string>();
    private readonly string? fixedRoot;

    public MusicCache(SafeHttp http, ILogger<MusicCache> logger, string root) : this(http, logger) => fixedRoot = root;

    private static long Capacity => Math.Clamp(Plugin.Instance?.Configuration.MusicCacheMb ?? 0, 0, 1_000_000) * 1024L * 1024;
    private string? Root => fixedRoot ?? (Plugin.Instance is { } plugin ? System.IO.Path.Combine(plugin.DataFolderPath, "music-cache") : null);
    private long Limit => fixedRoot is null ? Capacity : 64L * 1024 * 1024;

    public static readonly string[] Containers = ["flac", "m4a"];
    private const string Incoming = "incoming";
    private static bool Keepable(AudioTicket ticket) => MusicCatalog.IsId(ticket.TrackId) && Containers.Contains(ticket.Container)
        && (ticket.Lossless ? MusicCatalog.IsStream(ticket.Upstream) || Arcod.IsStream(ticket.Upstream) : MusicAudio.IsAudioAddress(ticket.Upstream));

    // What a song on this server is stored as, once its download has begun.
    public static string? Container(string trackId) => Entries.TryGetValue(trackId, out var entry) ? entry.Container : null;

    // Whether a song's download is under way.
    public static bool Fetching(string trackId) => Entries.TryGetValue(trackId, out var entry) && !entry.Complete;

    // The entry holding a format: the current one, or the lossy copy a running FLAC download replaces.
    private static Entry? Holding(string trackId, string container) => Entries.TryGetValue(trackId, out var entry)
        ? entry.Container == container ? entry : entry.Replaces is { Container: var old } replaced && old == container ? replaced : null : null;

    // The real size of a song once its download has begun, for apps that list it (Amperfy hides songs without one).
    public static long? Size(string trackId) => Entries.TryGetValue(trackId, out var entry) && entry.Size > 0 ? entry.Size : null;

    public void Warm(AudioTicket ticket)
    {
        if (Limit == 0 || Root is not { } root || ticket.Source == "disk" || !Keepable(ticket)) return;
        var (id, upstream) = (ticket.TrackId, ticket.Upstream);
        lock (Gate)
        {
            Scan(root);
            Entries.TryGetValue(id, out var known);
            // A YouTube copy still being fetched gives way when the catalog's FLAC turns up after all.
            if (known is { Complete: false, Container: not "flac", Replaces: null } && ticket.Lossless)
            {
                known.Stop?.Cancel();
                Entries.TryRemove(new KeyValuePair<string, Entry>(id, known));
                known = null;
            }
            // A song kept lossy from an outage is fetched again once the catalog's FLAC is on offer.
            var upgrade = known is { Complete: true, Container: not "flac" } && ticket.Lossless;
            if (known is not null && !upgrade)
            {
                known.Used = DateTime.UtcNow;
                // The file's age is what orders eviction after a restart.
                if (known.Complete)
                {
                    try { File.SetLastWriteTimeUtc(known.Path, known.Used); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    if (MusicGain.For(id) is null) Learn(id, known.Path);
                }
                return;
            }
            if (DateTime.UtcNow < coolUntil) return;
            var running = Entries.Values.Where(e => !e.Complete).ToList();
            if (running.Count >= Downloads)
            {
                // Someone skipped on: a download nobody has read from for a while gives way to the new song.
                if (running.Where(e => DateTime.UtcNow - e.Used > TimeSpan.FromSeconds(15)).MinBy(e => e.Used) is not { } idle) return;
                idle.Stop?.Cancel();
            }
            var entry = new Entry { Path = System.IO.Path.Combine(root, id + "." + ticket.Container), Container = ticket.Container, Used = DateTime.UtcNow,
                Stop = new CancellationTokenSource(TimeSpan.FromMinutes(15)), Replaces = upgrade ? known : null };
            Entries[id] = entry;
            _ = Task.Run(() => DownloadAsync(id, upstream, entry));
        }
    }

    // Whether songs can be kept here at all.
    public bool Keeps => Limit > 0 && Root is not null;
    public long LimitBytes => Limit;

    public void Favour(IEnumerable<string> trackIds)
    {
        lock (Gate) favoured = trackIds.ToHashSet();
    }

    // A whole song fetched by another program straight into the cache (yt-dlp, whose YouTube addresses only work
    // inside its own run). It is checked like any download, then kept and served from disk. Returns its size.
    public async Task<long> KeepAsync(string id, string container, Func<string, CancellationToken, Task> fetch, CancellationToken ct)
    {
        if (Limit == 0 || Root is not { } root || !MusicCatalog.IsId(id) || !Containers.Contains(container)) throw new ProviderException("Songs are not kept on this server.");
        Entry entry;
        lock (Gate)
        {
            Scan(root);
            if (Entries.TryGetValue(id, out var known))
            {
                if (!known.Complete) throw new ProviderException("This song is already being fetched.");
                if (known.Container != container) throw new ProviderException("This song is already kept in another format.");
                known.Used = DateTime.UtcNow;
                return known.Size;
            }
            // yt-dlp fetches count against the same few downloads at a time as the catalog's.
            if (Entries.Values.Count(e => !e.Complete) >= Downloads + 1) throw new ProviderException("The server is fetching other songs. Try again in a moment.");
            entry = new Entry { Path = System.IO.Path.Combine(root, id + "." + container), Container = container, Used = DateTime.UtcNow,
                Stop = CancellationTokenSource.CreateLinkedTokenSource(ct) };
            Entries[id] = entry;
        }
        // yt-dlp treats a name ending in ".part" as its own and drops it, so it writes under the final name into a
        // folder of its own, which is emptied at startup.
        var part = System.IO.Path.Combine(root, Incoming, id + "." + container);
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(part)!);
            Delete(part);
            await fetch(part, entry.Stop!.Token);
            var info = new FileInfo(part);
            if (!info.Exists || info.Length is <= 8 or > SongLimit) throw new ProviderException("YouTube sent no usable audio for this song.");
            var magic = new byte[8];
            await using (var check = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                if (await check.ReadAtLeastAsync(magic, 8, throwOnEndOfStream: false, ct) != 8 || !Looks(magic, container))
                    throw new ProviderException("YouTube sent no usable audio for this song.");
            File.Move(part, entry.Path, overwrite: true);
            Volatile.Write(ref entry.Size, info.Length);
            Volatile.Write(ref entry.Written, info.Length);
            entry.Complete = true;
            Trim();
            return info.Length;
        }
        finally
        {
            if (!entry.Complete)
            {
                Entries.TryRemove(new KeyValuePair<string, Entry>(id, entry));
                Delete(part);
            }
            lock (Gate)
            {
                entry.Stop?.Dispose();
                entry.Stop = null;
            }
        }
    }

    public void Load()
    {
        if (Limit > 0 && Root is { } root) lock (Gate) Scan(root);
    }

    // What the whole song is kept as, when it is on disk and can play while every source is out.
    public string? Kept(string trackId)
    {
        if (Limit == 0 || Root is not { } root) return null;
        lock (Gate) Scan(root);
        return Entries.TryGetValue(trackId, out var entry) ? entry.Complete ? entry.Container : entry.Replaces?.Container : null;
    }

    // The finished file, for FFmpeg's input; null while it is still being fetched or holds another format.
    public FileStream? OpenComplete(string trackId, string container)
    {
        if (Holding(trackId, container) is not { Complete: true } entry) return null;
        try
        {
            entry.Used = DateTime.UtcNow;
            return new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true);
        }
        catch (IOException) { return null; }
    }

    // Answers a request from disk when the song, or the part asked for, is there. Returns false, having written
    // nothing, when the caller should go to the catalog instead.
    public async Task<bool> ServeAsync(HttpContext context, AudioTicket ticket, string range, Func<bool> allowed)
    {
        var id = ticket.TrackId;
        if (Holding(id, ticket.Container) is not { } entry) return false;
        // A download that has started learns the song's size as soon as the catalog answers, which on a bad day takes
        // 20-40 s. Waiting for it (up to its own 45 s limit) beats a second request for the same song, which doubles
        // the load on a struggling catalog: the player then reads the file as it fills. A failed download leaves
        // the table at once, and the caller goes to the catalog itself.
        var size = Volatile.Read(ref entry.Size);
        for (var i = 0; size <= 0 && i < 1000 && Entries.TryGetValue(id, out var current) && ReferenceEquals(current, entry); i++)
        {
            await Task.Delay(50, context.RequestAborted);
            size = Volatile.Read(ref entry.Size);
        }
        if (size <= 0) return false;
        long first = 0, last = size - 1;
        if (range.Length > 0)
        {
            if (SubsonicController.ParseRange(range, size) is not var (from, to) || to < from) return false;
            if (from >= size)
            {
                context.Response.StatusCode = 416;
                context.Response.Headers.ContentRange = $"bytes */{size}";
                return true;
            }
            (first, last) = (from, to);
        }
        if (!entry.Complete && first > Volatile.Read(ref entry.Written) + Ahead) return false;
        FileStream file;
        try { file = new FileStream(entry.Complete ? entry.Path : entry.Path + ".part", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true); }
        catch (IOException)
        {
            // It may have been renamed into place a moment ago.
            try { file = new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true); }
            catch (IOException) { return false; }
        }
        await using (file)
        {
            var response = context.Response;
            response.StatusCode = range.Length > 0 ? 206 : 200;
            response.ContentType = MusicAudio.ContentType(entry.Container);
            response.Headers.AcceptRanges = "bytes";
            response.ContentLength = last - first + 1;
            if (range.Length > 0) response.Headers.ContentRange = $"bytes {first}-{last}/{size}";
            entry.Used = DateTime.UtcNow;
            if (HttpMethods.IsHead(context.Request.Method)) return true;
            var ct = context.RequestAborted;
            file.Position = first;
            var buffer = new byte[1 << 16];
            var remaining = last - first + 1;
            var waited = 0;
            try
            {
                while (remaining > 0)
                {
                    entry.Used = DateTime.UtcNow;
                    var available = entry.Complete ? size : Volatile.Read(ref entry.Written);
                    if (file.Position >= available)
                    {
                        // The download stopped before reaching this part: cut the connection rather than send a short file as whole.
                        // The wait outlasts the download's own 45 s stall limit, so a resume in progress gets its chance.
                        if (!Entries.TryGetValue(id, out var current) || !ReferenceEquals(current, entry) || ++waited > 1200) { context.Abort(); return true; }
                        await Task.Delay(50, ct);
                        continue;
                    }
                    waited = 0;
                    var read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, Math.Min(remaining, available - file.Position))), ct);
                    if (read == 0) { await Task.Delay(50, ct); continue; }
                    if (!allowed()) return true;
                    await response.Body.WriteAsync(buffer.AsMemory(0, read), ct);
                    remaining -= read;
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                // Headers are out with the full length; a short body must not pass for the whole song.
                if (!ct.IsCancellationRequested) context.Abort();
            }
        }
        return true;
    }

    private async Task DownloadAsync(string id, Uri upstream, Entry entry)
    {
        // YouTube sends a request without a range at about twice real time, and an open range at full speed.
        var ranged = entry.Container != "flac";
        var part = entry.Path + ".part";
        var ct = entry.Stop!.Token;
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(part)!);
            await using var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true);
            var buffer = new byte[1 << 16];
            // The catalog drops long downloads partway and sometimes answers a resume with a 5xx. Only attempts that
            // gain nothing count against the song, so a slow, choppy download still finishes.
            for (int failures = 0, attempts = 0; entry.Written < entry.Size || entry.Size == 0; attempts++)
            {
                if (failures >= 3 || attempts >= 30) return;
                var from = Volatile.Read(ref entry.Written);
                if (from > 0 && failures > 0) await Task.Delay(TimeSpan.FromSeconds(2 * failures), ct);
                using var response = await SafeHttp.PatientAsync(() => http.MediaAsync(upstream, TimeSpan.FromSeconds(45), ct, from == 0 && !ranged ? null : $"bytes={from}-"), ct,
                    outages: true);
                if (from == 0)
                {
                    var whole = ranged ? response.StatusCode == HttpStatusCode.PartialContent && response.Content.Headers.ContentRange is { From: 0 } r
                            && r.Length == response.Content.Headers.ContentLength
                        : response.StatusCode == HttpStatusCode.OK;
                    if (!whole || response.Content.Headers.ContentLength is not long size || size is <= 0 or > SongLimit)
                    {
                        logger.LogInformation("StreamFin music cache: {Id} not kept, the catalog answered {Status}", id, (int)response.StatusCode);
                        if (response.StatusCode == HttpStatusCode.TooManyRequests) coolUntil = DateTime.UtcNow.AddMinutes(2);
                        return;
                    }
                    Volatile.Write(ref entry.Size, size);
                }
                else if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != from)
                {
                    logger.LogInformation("StreamFin music cache: {Id} could not resume at byte {From}, the catalog answered {Status}", id, from, (int)response.StatusCode);
                    if (response.StatusCode == HttpStatusCode.TooManyRequests) coolUntil = DateTime.UtcNow.AddMinutes(2);
                    failures++;
                    continue;
                }
                await using var input = await response.Content.ReadAsStreamAsync(ct);
                try
                {
                    while (true)
                    {
                        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        idle.CancelAfter(TimeSpan.FromSeconds(45));
                        var read = await input.ReadAsync(buffer, idle.Token);
                        if (read == 0) break;
                        if (entry.Written + read > entry.Size) return;
                        await file.WriteAsync(buffer.AsMemory(0, read), ct);
                        await file.FlushAsync(ct);
                        // Players read the song from this file, so its tags never pass the Subsonic stream; read them here.
                        if (Interlocked.Add(ref entry.Written, read) is var written && written >= MusicGain.HeadBytes && written - read < MusicGain.HeadBytes
                            && entry.Container == "flac") Learn(id, part);
                    }
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested) { }
                if (Volatile.Read(ref entry.Written) == from) failures++;
                else failures = 0;
            }
            if (entry.Written != entry.Size) return;
            await file.DisposeAsync();
            var magic = new byte[8];
            await using (var check = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                if (await check.ReadAtLeastAsync(magic, 8, throwOnEndOfStream: false, ct) != 8 || !Looks(magic, entry.Container)) return;
            File.Move(part, entry.Path, overwrite: true);
            entry.Complete = true;
            if (entry.Container == "flac") Learn(id, entry.Path);
            Trim();
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or ProviderException or UnauthorizedAccessException)
        {
            logger.LogInformation("StreamFin music cache: {Id} not kept ({ErrorType})", id, ex.GetType().Name);
        }
        finally
        {
            if (!entry.Complete)
            {
                if (entry.Replaces is { } old) Entries.TryUpdate(id, old, entry);
                else Entries.TryRemove(new KeyValuePair<string, Entry>(id, entry));
                try { File.Delete(part); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            else if (entry.Replaces is { } old)
            {
                // A player partway through the lossy copy may still seek in it. A restart keeps only the FLAC.
                _ = Task.Delay(TimeSpan.FromMinutes(15)).ContinueWith(_ => Delete(old.Path), TaskScheduler.Default);
                logger.LogInformation("StreamFin music cache: {Id} is now kept as FLAC", id);
            }
            lock (Gate)
            {
                entry.Stop?.Dispose();
                entry.Stop = null;
            }
        }
    }

    // A FLAC starts with its marker, an MP4 with an ftyp box: anything else (an error page) is not a song.
    public static bool Looks(ReadOnlySpan<byte> head, string container) => container switch
    {
        "flac" => head.StartsWith("fLaC"u8),
        "m4a" => head.Length >= 8 && head[4..8].SequenceEqual("ftyp"u8),
        _ => false
    };

    // ReplayGain from the file's own tags, so a song kept from before a restart is levelled too.
    private static void Learn(string id, string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var head = new byte[MusicGain.HeadBytes];
            MusicGain.Remember(head.AsSpan(0, file.ReadAtLeast(head, head.Length, throwOnEndOfStream: false)), id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static (bool, DateTime) Order(string trackId, DateTime used, IReadOnlySet<string> favourites) => (favourites.Contains(trackId), used);

    // Oldest first, favourites last, until the songs fit. Songs still downloading count too. A song played in the last
    // minute stays over the limit, but only up to a quarter more: past that, even recent songs go.
    private void Trim()
    {
        lock (Gate)
        {
            var kept = Entries.Where(e => e.Value.Complete).OrderBy(e => Order(e.Key, e.Value.Used, favoured)).ToList();
            var total = kept.Sum(e => e.Value.Size) + Entries.Values.Where(e => !e.Complete).Sum(e => Math.Max(Volatile.Read(ref e.Written), Volatile.Read(ref e.Size)));
            foreach (var (id, entry) in kept)
            {
                if (total <= Limit) break;
                if (DateTime.UtcNow - entry.Used < TimeSpan.FromMinutes(1) && total <= Limit + Limit / 4) continue;
                if (!Entries.TryRemove(new KeyValuePair<string, Entry>(id, entry))) continue;
                try { File.Delete(entry.Path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                total -= entry.Size;
            }
        }
    }

    // One file that will not go must not stop the rest of the folder from being read.
    private static void Delete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // What an earlier run left: finished songs are kept (their age orders eviction), half-fetched ones go.
    private void Scan(string root)
    {
        if (scanned == root) return;
        scanned = root;
        try
        {
            if (!Directory.Exists(root)) return;
            foreach (var path in Directory.EnumerateFiles(root))
            {
                var name = System.IO.Path.GetFileName(path);
                if (name.Split('.') is [var id, var container] && MusicCatalog.IsId(id) && Containers.Contains(container))
                {
                    var info = new FileInfo(path);
                    var entry = new Entry { Path = path, Container = container, Size = info.Length, Written = info.Length, Complete = true, Used = info.LastWriteTimeUtc };
                    // Should a song be kept twice, the FLAC wins and the lossy copy goes.
                    if (Entries.TryGetValue(id, out var other) && (other.Container == "flac" || container != "flac")) Delete(path);
                    else
                    {
                        if (other is not null) Delete(other.Path);
                        Entries[id] = entry;
                    }
                }
                else if (name.EndsWith(".part", StringComparison.Ordinal)) Delete(path);
            }
            var incoming = System.IO.Path.Combine(root, Incoming);
            if (Directory.Exists(incoming)) foreach (var path in Directory.EnumerateFiles(incoming)) Delete(path);
            Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { logger.LogWarning("StreamFin music cache could not be read ({ErrorType})", ex.GetType().Name); }
    }
}
