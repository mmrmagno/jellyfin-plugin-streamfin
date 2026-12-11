using System.Net;
using Jellyfin.Data.Enums;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Caching.Memory;
using System.Text.Json;
using System.Text;
using System.Text.RegularExpressions;
using StreamFin;
using static Harness;


var titles = AnimeGgSource.ParseSearch("<a href=\"/series/test-show\" class=\"mse\"><h2>Test &amp; Show</h2></a><a href=\"/series/test-show\" class=\"mse\"><h2>Duplicate</h2></a>");
Check(titles.Count == 1 && titles[0].Title == "Test & Show", "search decodes entities and deduplicates");
var episodes = AnimeGgSource.ParseEpisodes("<a href=\"/test-episode-10\" class=\"anm_det_pop\"><strong>10</strong><i class=\"anititle\">Ten</i></a><a href=\"/test-episode-2\" class=\"anm_det_pop\"><strong>2</strong><i class=\"anititle\">Two</i></a><a href=\"/test-episode-2.5\" class=\"anm_det_pop\"><strong>2.5</strong><i class=\"anititle\">Special</i></a>");
Check(episodes.Select(e => e.Number).SequenceEqual(new decimal[] { 2, 2.5m, 10 }), "episodes sort numerically and preserve specials");
Check(AnimeGgSource.ParseEpisodes("<a href=\"/test-episode-" + new string('9', 40) + "\" class=\"anm_det_pop\"><strong>1</strong><i class=\"anititle\">Huge</i></a><a href=\"/test-episode-3\" class=\"anm_det_pop\"><strong>3</strong><i class=\"anititle\">Three</i></a>")
    .Single().Number == 3, "an episode number too large to be real is skipped, not a crash");
Reject(() => AnimeGgSource.ParseSubEmbed("<div id=\"dubbed-Animegg\"><iframe src=\"/embed/999\">"), "dub-only episode is rejected");
Check(AnimeGgSource.ParseSubEmbed("<div id=\"subbed-Animegg\" class=\"tab-pane\">\n<iframe src=\"/embed/123\">") == "/embed/123", "selects the subtitled embed");
var videos = AnimeGgSource.ParseVideos("var videoSources = [{file: \"/play/1/video.mp4\", label: \"480p\"},{file: \"/play/2/video.mp4\", label: \"1080p\"}];");
Check(videos[0].Quality == "1080p" && videos[0].Url.Host == "www.animegg.org", "highest source quality and absolute URL");
Reject(() => AnimeGgSource.ParseVideos("<script>throw new Error('not data')</script>"), "malformed embed has an explicit failure");
Reject(() => AnimeGgSource.ParseVideos("var videoSources = [{file: \"https://localhost/private\", label: \"1080p\"}];"), "malicious media destination rejected");
foreach (var id in new[] { "../config", "https://evil.example", "test?override=x", "a/b", "" }) Reject(() => AnimeGgSource.ValidateId(id), "invalid ID " + id);
foreach (var uri in new[] { "http://www.animegg.org/", "https://animegg.org.evil.example/", "https://user@www.animegg.org/", "https://127.0.0.1/", "https://vidcache.net:22/" })
    Reject(() => SafeHttp.Validate(new Uri(uri), true), "unsafe URL " + uri);
foreach (var address in new[] { "127.0.0.1", "10.0.0.1", "172.16.0.1", "192.168.1.1", "169.254.169.254", "100.64.0.1", "::1", "::ffff:127.0.0.1", "fd00::1", "fe80::1",
    "0.0.0.0", "192.0.0.8", "192.0.2.1", "198.51.100.7", "203.0.113.9", "192.88.99.1", "2002:c0a8:0101::1", "2001:db8::1", "2001:0:4136:e378::1", "ff02::1", "255.255.255.255" })
    Check(!SafeHttp.IsPublicAddress(IPAddress.Parse(address)), "private address rejected " + address);
Check(SafeHttp.IsPublicAddress(IPAddress.Parse("1.1.1.1")) && SafeHttp.IsPublicAddress(IPAddress.Parse("2002:0101:0101::1")) && SafeHttp.IsPublicAddress(IPAddress.Parse("2606:4700::1111")), "public IPv4, public 6to4 and global IPv6 accepted");
Check(SafeHttp.IsPublicAddress(IPAddress.Parse("64:ff9b::101:101")) && !SafeHttp.IsPublicAddress(IPAddress.Parse("64:ff9b::a00:1")) && !SafeHttp.IsPublicAddress(IPAddress.Parse("64:ff9b::7f00:1")), "NAT64 judged by its embedded IPv4");
Check(AniListCatalog.CurrentSeason(new DateTime(2026, 10, 1)) == ("FALL", 2026), "October season boundary");
Check(AniListCatalog.CurrentSeason(new DateTime(2027, 1, 1)) == ("WINTER", 2027), "January season boundary");
Check(!Plugin.Allows(Guid.NewGuid()) && !Plugin.Allows(Guid.Empty), "unconfigured plugin denies all accounts");
var ordinary = new Anime(1, "Example", [], 2026, "", null, 24, false, ["Action"]);
Check(AniListCatalog.IsAllowed(ordinary, true, true), "ordinary anime passes both filters");
Check(!AniListCatalog.IsAllowed(ordinary with { IsAdult = true }, true, false), "adult filter excludes explicit titles");
Check(!AniListCatalog.IsAllowed(ordinary with { Genres = ["Ecchi"] }, false, true), "ecchi filter applies independently of adult flag");
Check(AniListCatalog.IsAllowed(ordinary with { Genres = ["Ecchi"] }, true, false), "ecchi option can be disabled separately");
Check(AniListCatalog.IsAllowed(ordinary with { IsAdult = true }, false, false), "filters respect explicitly disabled configuration");
var heavenTitles = AnimeHeavenSource.ParseSearch("""
<div class='similarimg'><a href='anime.php?abc12'><img alt='Test &amp; Show' src='cover'></a></div>
<a href="anime.php?abc12"><img alt="Duplicate"></a><a href='anime.php?dub12'><img alt='Test Show (Dub)'></a>
<a href='advert.php?x'><img alt='Ad'></a>
""");
Check(heavenTitles.Count == 1 && heavenTitles[0] == new SourceTitle("abc12", "Test & Show"), "AnimeHeaven search decodes, deduplicates and excludes dub entries");
var heavenEpisodes = AnimeHeavenSource.ParseEpisodes("""
<a id = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" onclick='ignored()'><div class='watch2'>10</div></a>
<a id='aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'><div class="watch2">2.5</div></a>
<a id='aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'><div class='watch2'>2.5</div></a>
""");
Check(heavenEpisodes.Select(e => e.Number).SequenceEqual(new[] { 2.5m, 10m }), "AnimeHeaven episodes use stable keys and numeric order");
foreach (var bad in new[] { "../x", "a&other=1", "a;key=evil", "a/b", "", "https://localhost" })
    Reject(() => AnimeHeavenSource.ValidateId(bad), "AnimeHeaven rejects identifier " + bad);
Reject(() => AnimeHeavenSource.ValidateId("abc12", episode: true), "AnimeHeaven gate requires an episode key");
var heavenVideo = AnimeHeavenSource.ParseVideos("""<video><source src='https://co.animeheaven.me/video.mp4?token&amp;expiry' type='video/mp4'></video>""")[0];
Check(heavenVideo.Url.Query == "?token&expiry" && heavenVideo.HardcodedEnglishSubtitles, "AnimeHeaven parses escaped MP4 URL");
Check(heavenVideo.Headers["Referer"] == "https://animeheaven.me/" && heavenVideo.Headers["Origin"] == "https://animeheaven.me", "provider-specific media headers");
Reject(() => AnimeHeavenSource.ParseVideos("<script>execute()</script>"), "AnimeHeaven missing video fails explicitly");
foreach (var bad in new[] { "https://localhost/video.mp4", "http://co.animeheaven.me/video.mp4", "https://co.animeheaven.me:8161/video.mp4", "https://co.animeheaven.me.evil.example/video.mp4", "https://co.animeheaven.me/private", "https://ax.animeheaven.me/video.mp4" })
    Reject(() => AnimeHeavenSource.ParseVideos($"<source src='{bad}'>"), "AnimeHeaven rejects stream " + bad);
var rotated = AnimeHeavenSource.ParseVideos("""<source src='https://unknown.example/video.mp4'><source src='https://ct.animeheaven.me/video.mp4?valid'>""");
Check(rotated.Count == 1 && rotated[0].Url.Host == "ct.animeheaven.me", "unrecognized rotated CDN cannot hide a validated backup");
var decoy = AnimeHeavenSource.ParseVideos("""<source src='https://ax.animeheaven.me/video.mp4?a'><source src='https://po.animeheaven.me/video.mp4?a'>""");
Check(decoy.Count == 1 && decoy[0].Url.Host == "po.animeheaven.me", "AnimeHeaven skips the decoy clip host");
SafeHttp.Validate(heavenVideo.Url, true);
Check(true, "AnimeHeaven CDN permitted for media");
Reject(() => SafeHttp.Validate(heavenVideo.Url, false), "AnimeHeaven CDN excluded from metadata requests");
Reject(() => SafeHttp.Validate(new Uri("https://other.animeheaven.me/video.mp4"), true), "unreviewed AnimeHeaven subdomain denied");
var legacyKey = SourceRegistry.Key("animegg", "cowboy-bebop-episode-1");
Check(legacyKey == "cowboy-bebop-episode-1" && SourceRegistry.Split(legacyKey) == ("animegg", legacyKey), "legacy AnimeGG IDs unchanged");
Check(SourceRegistry.Split(SourceRegistry.Key("animeheaven", "abc12")) == ("animeheaven", "abc12"), "provider keys round trip without collisions");
var config = new Configuration { Enabled = true, AnimeGgEnabled = false, AnimeHeavenEnabled = true };
Check(!SourceRegistry.IsEnabled("animegg", config) && SourceRegistry.IsEnabled("animeheaven", config), "provider enable switches are independent");
Check(!SourceRegistry.IsEnabled("unknown", config) && !SourceRegistry.IsEnabled("animeheaven", new Configuration()), "unknown or globally disabled providers denied");
var matched = await SourceRegistry.MatchAsync(new FakeSource((_, _) => Task.FromResult<IReadOnlyList<SourceTitle>>([new("a", "Example"), new("b", "Example Season 2")])), ordinary, default);
Check(matched.Titles.Count == 1 && matched.Titles[0].Id == "a", "source matching prefers exact title over another season");
var unrelated = await SourceRegistry.MatchAsync(new FakeSource((_, _) => Task.FromResult<IReadOnlyList<SourceTitle>>([new("ad", "Unrelated promoted title")])), ordinary, default);
Check(unrelated.Titles.Count == 0, "unrelated promoted titles cannot become source matches");
var failure = await SourceRegistry.MatchAsync(new FakeSource((_, _) => throw new HttpRequestException("upstream failure")), ordinary, default);
Check(failure.Error is not null && failure.Titles.Count == 0, "one provider failure becomes a source-specific status");
{
    var both = new Configuration { Enabled = true, ZokoEnabled = false, AnimeGgEnabled = true, AnimeHeavenEnabled = true };
    var video = new ResolvedVideo(new Uri("https://example.org/v.mp4"), "720p", new Dictionary<string, string>(), true);
    var broken = new SiteFake("animegg", [new("gg", "Example")], [new("gg-3", 3, "Three")], _ => throw new ProviderException("down"));
    var working = new SiteFake("animeheaven", [new("ah", "Example")], [new("ah-2", 2, "Two"), new("ah-3", 3, "Three")], id => [video]);
    var registry = new SourceRegistry([broken, working]);
    var played = await registry.ResolveWithFallbackAsync(ordinary, 3, "gg-3", default, both);
    Check(played.Key == "animeheaven:ah-3", "an episode the chosen site cannot play comes from another site with the same title and number");
    await RejectAsync(() => registry.ResolveWithFallbackAsync(ordinary, null, "gg-3", default, both), "without a known episode number no other site is tried");
    await RejectAsync(() => registry.ResolveWithFallbackAsync(ordinary, 3, "gg-3", default, new Configuration { Enabled = true, AnimeGgEnabled = true, AnimeHeavenEnabled = true, AnimeProviderFallback = false }), "the fallback can be switched off");
    var twoTitles = new SiteFake("animeheaven", [new("ah", "Example"), new("ah2", "Example")], [new("ah-3", 3, "Three")], id => [video]);
    await RejectAsync(() => new SourceRegistry([broken, twoTitles]).ResolveWithFallbackAsync(ordinary, 3, "gg-3", default, both), "two sites' titles of the same name are never guessed between");
    Check((await registry.ResolveWithFallbackAsync(ordinary, 2, "animeheaven:ah-2", default, both)).Key == "animeheaven:ah-2", "the chosen site plays when it can");
    await RejectAsync(() => registry.ResolveWithFallbackAsync(ordinary, 3, "sp-3", default, both), "an episode of a special or another season listed beside the title never falls back");
    await RejectAsync(() => registry.ResolveWithFallbackAsync(ordinary, 0, "gg-3", default, both), "an episode without a real number never falls back");
    await RejectAsync(() => registry.ResolveWithFallbackAsync(ordinary, 3, "gg-3", default, both, listedExact: false), "a site folder listed as a loose match never falls back");
    Check((await registry.ResolveWithFallbackAsync(ordinary, 3, "zz-3", default, both, listedExact: true)).Key == "animeheaven:ah-3", "a listing that showed the exact title is enough while the chosen site is down");
    Check(SourceRegistry.IsExact(new("x", "EXAMPLE", 2026), ordinary) && !SourceRegistry.IsExact(new("x", "Example", 2019), ordinary) && !SourceRegistry.IsExact(new("x", "Example 2"), ordinary),
        "an exact title has the same name and, when given, the same year");
}
{
    var now = DateTimeOffset.UtcNow;
    using var fresh = new FreshCache<string>(v => v.Length > 0, clock: () => now);
    var loads = 0;
    Task<string> Load(CancellationToken _) { loads++; return Task.FromResult("v" + loads); }
    Check(await fresh.GetAsync("k", TimeSpan.FromMinutes(5), Load, default) == "v1" && await fresh.GetAsync("k", TimeSpan.FromMinutes(5), Load, default) == "v1" && loads == 1,
        "a known answer is reused while it is fresh");
    now += TimeSpan.FromMinutes(6);
    var old = await fresh.GetAsync("k", TimeSpan.FromMinutes(5), Load, default);
    for (var i = 0; i < 50 && loads < 2; i++) await Task.Delay(10);
    await Task.Delay(20);
    Check(old == "v1" && loads == 2 && await fresh.GetAsync("k", TimeSpan.FromMinutes(5), Load, default) == "v2", "an expired answer comes back at once while a fresh one loads behind it");
    now += TimeSpan.FromMinutes(6);
    var lastGood = await fresh.GetAsync("k", TimeSpan.FromMinutes(5), _ => throw new HttpRequestException("down"), default);
    await Task.Delay(50);
    Check(lastGood == "v2" && await fresh.GetAsync("k", TimeSpan.FromMinutes(5), _ => throw new HttpRequestException("down"), default) == "v2",
        "a failed refresh keeps the last good answer");
    await RejectAsync(() => fresh.GetAsync("new", TimeSpan.FromMinutes(5), _ => throw new ProviderException("down"), default), "a first load that fails is reported");
}
{
    Task<(int[] Items, bool More)> Page(int n) => n == 3 ? throw new HttpRequestException("down") : Task.FromResult((new[] { n * 10, n * 10 + 1, 11 }, n < 9));
    var three = await Pages.LoadAsync(1, 2, 100, Page, p => p.Items, p => p.More, x => x);
    Check(three.Items.SequenceEqual([10, 11, 20, 21]) && three.Next == 3, "a folder joins several pages, lists a title once and continues after them");
    var broken = await Pages.LoadAsync(2, 3, 100, Page, p => p.Items, p => p.More, x => x);
    Check(broken.Items.SequenceEqual([20, 21, 11]) && broken.Next == 3, "a later page that fails ends the folder there, to be tried again");
    var end = await Pages.LoadAsync(8, 5, 100, Page, p => p.Items, p => p.More, x => x);
    Check(end.Items.Count == 5 && end.Next is null, "the last page ends the folder");
    await RejectAsync(() => Pages.LoadAsync(3, 2, 100, n => n == 3 ? throw new ProviderException("down") : Page(n), p => p.Items, p => p.More, x => x), "a first page that fails fails the folder");
}
{
    var video = new VideoHealth();
    video.Started("animegg", TimeSpan.FromSeconds(30));
    video.Started("zoko", TimeSpan.FromSeconds(2));
    Check(video.Fastest(new[] { "animegg", "animeheaven", "zoko" }, x => x).SequenceEqual(["zoko", "animegg", "animeheaven"]), "the quickest site is tried first, untimed sites after the timed ones");
    for (var i = 0; i < 5; i++) video.Failed("animeheaven", new ProviderException("This episode is not on the site."), default);
    Check(video.Usable("animeheaven"), "an episode missing from a site never counts against the site");
    for (var i = 0; i < 3; i++) video.Failed("zoko", new HttpRequestException("no connection"), default);
    Check(!video.Usable("zoko") && video.Fastest(new[] { "zoko", "animegg" }, x => x).First() == "animegg" && video.Describe("zoko")!.Contains("not answering"),
        "a site that keeps failing to answer counts as down and goes last");
    video.Breaker("zoko").Checked(DateTime.UtcNow, null);
    Check(!video.Usable("zoko"), "a site back from an outage is used again only after several good checks");
    var broken = new SiteFake("animegg", [new("gg", "Example")], [new("gg-3", 3, "Three")], _ => throw new HttpRequestException("down"));
    var working = new SiteFake("animeheaven", [new("ah", "Example")], [new("ah-3", 3, "Three")], _ => [new ResolvedVideo(new Uri("https://example.org/v.mp4"), "720p", new Dictionary<string, string>(), true)]);
    var down = new VideoHealth();
    for (var i = 0; i < 3; i++) down.Failed("animegg", new HttpRequestException("no connection"), default);
    var played = await new SourceRegistry([broken, working], down).ResolveWithFallbackAsync(ordinary, 3, "gg-3", default,
        new Configuration { Enabled = true, AnimeGgEnabled = true, AnimeHeavenEnabled = true }, listedExact: true);
    Check(played.Key == "animeheaven:ah-3", "a site known to be down is skipped straight to another that has the episode");
    var slow = new VideoHealth();
    for (var i = 0; i < 5; i++) slow.Started("animegg", TimeSpan.FromSeconds(90));
    Check(slow.Usable("animegg"), "a site that is only slow is never counted as down");
    var tested = new VideoHealth();
    tested.Checked("zoko", new VideoCheck("HTTP 502", true), manual: true);
    tested.Checked("animegg", new VideoCheck("search: a well-known title was not found", false), manual: false);
    Check(tested.Usable("zoko") && tested.Usable("animegg"), "one failed manual test, or a test title gone from a site, does not take a working site down");
    for (var i = 0; i < 3; i++) tested.Failed("zoko", new HttpRequestException("no connection"), default);
    var key = tested.Key;
    for (var i = 0; i < 3; i++) tested.Started("zoko", TimeSpan.FromSeconds(2));
    Check(tested.Usable("zoko") && tested.Key != key, "episodes that play bring a site back, and listings are made again when it comes back");
}
using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    try { await SourceRegistry.MatchAsync(new FakeSource((_, ct) => Task.FromCanceled<IReadOnlyList<SourceTitle>>(ct)), ordinary, cancelled.Token); throw new Exception("Cancellation swallowed"); }
    catch (OperationCanceledException) { Check(true, "navigation cancellation propagates"); }
}
var redirectResponse = AnimeHeavenPages.ParseResponse("HTTP/1.1 302 Found\r\nLocation: /gate.php\r\n\r\n");
Check(redirectResponse.Status == 302 && redirectResponse.Location == "/gate.php", "curl page redirects are parsed for validation before following");
Check(AnimeHeavenPages.ParseResponse("HTTP/2 200\r\nContent-Type: text/html\r\n\r\n<body>ok</body>").Body == "<body>ok</body>", "curl page headers are separate from body");
Reject(() => AnimeHeavenPages.ParseResponse("<html>not an HTTP response</html>"), "malformed curl response rejected");

var window = new RateWindow(3, TimeSpan.FromMinutes(1));
var t0 = new DateTime(2026, 10, 26, 12, 0, 0, DateTimeKind.Utc);
Check(Enumerable.Range(0, 3).All(_ => window.Reserve(t0, TimeSpan.FromSeconds(8)) == TimeSpan.Zero), "rate window grants its budget immediately");
Check(window.Reserve(t0, TimeSpan.FromSeconds(8)) is null, "rate window refuses a slot further away than the caller will wait");
Check(window.Reserve(t0, TimeSpan.FromMinutes(2)) == TimeSpan.FromMinutes(1), "rate window schedules the next slot after the oldest expires");
Check(window.Reserve(t0.AddMinutes(1), TimeSpan.FromSeconds(8)) == TimeSpan.Zero, "rate window frees slots as the window slides");
var blocked = new RateWindow(30, TimeSpan.FromMinutes(1));
blocked.Exhaust(t0, TimeSpan.FromSeconds(40));
Check(blocked.Reserve(t0, TimeSpan.FromSeconds(8)) is null && blocked.Reserve(t0.AddSeconds(40), TimeSpan.Zero) == TimeSpan.Zero, "an upstream 429 blocks the budget until Retry-After");

JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;
var airing = AniListCatalog.Parse(Json("""{"id":1,"idMal":52991,"title":{"romaji":"Sousou no Frieren","english":"Frieren","native":null},"synonyms":[],"startDate":{"year":2023},"description":"x","coverImage":{"large":"https://s4.anilist.co/a.jpg"},"duration":24,"isAdult":false,"genres":["Drama"],"episodes":28,"nextAiringEpisode":{"episode":11}}"""));
Check(airing.MalId == 52991 && airing.AvailableEpisodes == 10, "airing anime lists episodes up to the next one");
Check(AniListCatalog.Parse(Json("""{"id":2,"idMal":null,"title":{"romaji":"Done"},"synonyms":[],"startDate":{"year":null},"description":null,"coverImage":{"large":null},"duration":null,"isAdult":false,"genres":[],"episodes":12,"nextAiringEpisode":null}""")) is { MalId: null, AvailableEpisodes: 12 }, "finished anime uses its episode total");
Check(AniListCatalog.Parse(Json("""{"id":3,"title":{"romaji":"Soon"},"synonyms":[],"startDate":{"year":2027},"coverImage":{},"isAdult":false,"genres":[],"episodes":12,"nextAiringEpisode":{"episode":1}}""")).AvailableEpisodes is null, "an anime before its first episode lists nothing");

string Blob(string json) { var raw = System.Text.Encoding.UTF8.GetBytes(json); var key = "otaku-embed-v1"u8.ToArray(); for (var i = 0; i < raw.Length; i++) raw[i] ^= key[i % key.Length]; return Convert.ToBase64String(raw); }
var embed = $"<script>window.__P=\"{Blob("""{"src":"https://hls.example.top/p/a/master.m3u8","subtitles":[{"lang":"pt","label":"Portuguese","src":"https://hls.example.top/v/pt.vtt"},{"lang":"en","label":"English","default":true,"src":"https://hls.example.top/v/en.vtt"},{"lang":"en","label":"Local","src":"https://127.0.0.1/x.vtt"}]}""")}\";</script>";
var zoko = HiAnimeSource.ParseEmbed(embed)[0];
Check(zoko.Hls && zoko.Url.AbsoluteUri == "https://hls.example.top/p/a/master.m3u8" && zoko.Headers["Referer"] == "https://zokoanime.video/", "HiAnime player configuration decodes to an HLS stream with its referrer");
Check(zoko.Subtitles!.Select(x => x.Language).SequenceEqual(["en", "pt"]), "HiAnime subtitles put English first and drop private destinations");
Reject(() => HiAnimeSource.ParseEmbed($"<script>window.__P=\"{Blob("""{"src":"https://hls.example.top/m.m3u8","subtitles":[{"lang":"pt","label":"Portuguese","src":"https://hls.example.top/pt.vtt"}]}""")}\";</script>"), "HiAnime without English subtitles is refused");
Reject(() => HiAnimeSource.ParseEmbed($"<script>window.__P=\"{Blob("""{"src":"https://10.0.0.5/m.m3u8","subtitles":[]}""")}\";</script>"), "HiAnime stream on a private address is refused");
Reject(() => HiAnimeSource.ParseEmbed("<html>episode missing</html>"), "HiAnime page without a player fails explicitly");
string Failure(Action action) { try { action(); } catch (ProviderException ex) { return ex.Message; } return ""; }
Check(Failure(() => HiAnimeSource.ParseEmbed("<div class=\"err\">// Error 404</div><p>We couldn't find anything to play here.</p>")).Contains("does not have this episode")
    && Failure(() => HiAnimeSource.ParseEmbed("<html>episode missing</html>")).Contains("changed its player page"), "HiAnime tells a missing episode from a changed player page");
var rotatedKey = "otaku-embed-v2"u8.ToArray();
string BlobWith(byte[] key, string json) { var raw = System.Text.Encoding.UTF8.GetBytes(json); for (var i = 0; i < raw.Length; i++) raw[i] ^= key[i % key.Length]; return Convert.ToBase64String(raw); }
var rotatedPage = $"<script>window.__P=\"{BlobWith(rotatedKey, """{"src":"https://hls.example.top/m.m3u8","subtitles":[{"lang":"en","label":"English","src":"https://hls.example.top/en.vtt"}]}""")}\";</script>";
try { HiAnimeSource.ParseEmbed(rotatedPage); throw new Exception("FAIL: HiAnime with a new key decoded with the old one"); }
catch (HiAnimeSource.KeyChangedException) { Check(true, "HiAnime reports a changed key as such"); }
Check(HiAnimeSource.ParseKey("const OBF_KEY = 'otaku-embed-v2';\nfunction xor(s) {}") is { } read && read.SequenceEqual(rotatedKey)
    && HiAnimeSource.ParseEmbed(rotatedPage, rotatedKey)[0].Url.Host == "hls.example.top", "HiAnime reads a new key from the player script and decodes with it");
Check(HiAnimeSource.ParseKey("const OBF_KEY = \"x\";") is null && HiAnimeSource.ParseKey("const OBF_KEY = 'has space';") is null && HiAnimeSource.ParseKey("") is null, "HiAnime ignores a key that is too short or not plain");
foreach (var bad in new[] { "0", "12a", "1/2", "../1", "123456789012" }) Reject(() => HiAnimeSource.ValidateId(bad), "HiAnime rejects identifier " + bad);
Reject(() => HiAnimeSource.ValidateId("52991", episode: true), "HiAnime episode IDs need an episode number");
var zokoSource = new HiAnimeSource(new SafeHttp());
var direct = await SourceRegistry.MatchAsync(zokoSource, airing, default);
Check(direct.Titles.Single().Id == "52991", "HiAnime matches by MyAnimeList ID without searching");
Check((await SourceRegistry.MatchAsync(zokoSource, ordinary, default)).Error is not null, "HiAnime explains a title without a MyAnimeList entry");
var zokoEpisodes = await zokoSource.EpisodesAsync("52991", airing, default);
Check(zokoEpisodes.Count == 10 && zokoEpisodes[9].Id == "52991-10" && zokoEpisodes[9].Number == 10, "HiAnime lists the aired episodes");
await RejectAsync(() => zokoSource.EpisodesAsync("1", airing, default), "HiAnime refuses an entry that belongs to another title");
await RejectAsync(() => zokoSource.EpisodesAsync("52991", airing with { AvailableEpisodes = null }, default), "HiAnime refuses an unknown episode count");
Check(SourceRegistry.Key("zoko", "52991") == "zoko:52991" && SourceRegistry.Split("zoko:52991-3") == ("zoko", "52991-3"), "HiAnime keys use the provider prefix");
Check(SourceRegistry.IsEnabled("zoko", new Configuration { Enabled = true }) && !SourceRegistry.IsEnabled("zoko", new Configuration { Enabled = true, ZokoEnabled = false }), "HiAnime has its own switch");

Check(Languages.Code("en", "x") == "en" && Languages.Code("pt-BR", "x") == "pt" && Languages.Code("", "English [CC]") == "en" && Languages.Code("", "Klingon") == "und", "subtitle languages map to two-letter codes");
Check(Languages.Arrange(Enumerable.Range(0, 12).Select(i => new Subtitle("L" + i, i == 7 ? "en" : "fr", new Uri($"https://s.example/{i}.vtt")))).Count == 8
    && Languages.Arrange([new Subtitle("F", "fr", new Uri("https://s.example/f.vtt")), new Subtitle("E", "en", new Uri("https://s.example/e.vtt"))])[0].Language == "en", "subtitle tracks are capped with English first");
Check(Languages.Arrange([new Subtitle("Subtitles", "und", new Uri("https://s.example/a.vtt")), new Subtitle("English", "en", new Uri("https://s.example/a.vtt"))]).Single().Language == "en", "a track listed twice keeps its English entry");

var links = new HlsLinks();
var master = Hls.RewriteMaster("""
#EXTM3U
#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="Japanese",DEFAULT=YES,URI="audio/ja.m3u8"
#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="other",NAME="Dub",URI="audio/en.m3u8"
#EXT-X-MEDIA:TYPE=SUBTITLES,GROUP-ID="subs",NAME="Old",URI="subs/old.m3u8"
#EXT-X-STREAM-INF:BANDWIDTH=900000,RESOLUTION=640x360,AUDIO="aud"
360/index.m3u8
#EXT-X-STREAM-INF:BANDWIDTH=5300000,RESOLUTION=1920x1080,AUDIO="aud",SUBTITLES="subs"
https://cdn2.example.top/1080/index.m3u8
#EXT-X-I-FRAME-STREAM-INF:BANDWIDTH=100,URI="iframe.m3u8"
""", new Uri("https://cdn.example.top/p/a/master.m3u8"), links);
Check(!master.Contains("cdn") && !master.Contains("Dub") && !master.Contains("Old") && !master.Contains("iframe") && master.Contains("RESOLUTION=1920x1080"), "master keeps only the best variant and the audio it uses");
Check(links.Get(Hls.FirstVariant(master))!.AbsoluteUri == "https://cdn2.example.top/1080/index.m3u8" && links.Get(0)!.AbsoluteUri == "https://cdn.example.top/p/a/audio/ja.m3u8", "relayed links resolve relative and absolute playlist addresses");
Check(!master.Contains("SUBTITLES"), "upstream subtitle renditions are dropped, Jellyfin cannot extract them from a remote stream");
var media = Hls.RewriteMedia("""
#EXTM3U
#EXT-X-TARGETDURATION:10
#EXT-X-KEY:METHOD=AES-128,URI="https://keys.example.top/k.bin"
#EXT-X-MAP:URI="init.mp4"
#EXTINF:9.5,
seg_00000.ts.jpg
#EXTINF:4.25,
https://hls1.example.cfd/s/1080/seg_00001.m4s
#EXT-X-ENDLIST
""", new Uri("https://cdn2.example.top/1080/index.m3u8"), links);
Check(!media.Contains("example") && !media.Contains("p/") && Regex.IsMatch(media, @"METHOD=AES-128,URI=""\d+\.ts""") && Regex.IsMatch(media, @"#EXT-X-MAP:URI=""\d+\.mp4""") && Regex.IsMatch(media, @"\n\d+\.ts\n") && Regex.IsMatch(media, @"\n\d+\.m4s\n"), "media playlists relay keys, init segments and segments as siblings of the playlist, with recognised extensions");
Check(Math.Abs(Hls.Duration(media) - 13.75) < 0.001, "playlist duration sums its segments");
Check(Hls.WebVtt("\uFEFF1\r\n00:00:20,240 --> 00:00:29,210\r\nHello\r\n") == "WEBVTT\n\n1\n00:00:20.240 --> 00:00:29.210\nHello\n" && Hls.WebVtt("WEBVTT\n\n00:20.240 --> 00:29.210\nHi\n").StartsWith("WEBVTT\n\n00:20"), "SubRip subtitles become WebVTT, WebVTT passes through");
Reject(() => Hls.WebVtt("<html>blocked</html>"), "a subtitle URL returning a web page is refused");
Check(Hls.WebVtt(" \nWEBVTT\n\n00:20.240 --> 00:29.210\nHi\n").StartsWith("WEBVTT\n", StringComparison.Ordinal), "WebVTT with leading blank lines starts with its header");
Contained(() => SafeHttp.ValidateOpen(new Uri("https://x\u0627.example.top/")), "a host that breaks IDN rules never escapes as a URI error");
Contained(() => Hls.RewriteMedia("#EXTM3U\n#EXTINF:5,\nhttps://x\u0627.example.top/seg.ts\n", new Uri("https://cdn.example.top/a.m3u8"), links), "a playlist segment on a host that breaks IDN rules never escapes as a URI error");
Reject(() => Hls.RewriteMedia("#EXTM3U\n#EXTINF:5,\nhttps://192.168.1.10/seg.ts\n", new Uri("https://cdn.example.top/a.m3u8"), links), "playlist segment on a private address is refused");
Reject(() => Hls.RewriteMedia("#EXTM3U\n#EXTINF:5,\nfile:///etc/passwd\n", new Uri("https://cdn.example.top/a.m3u8"), links), "playlist segment with a local scheme is refused");
var hostile = Hls.RewriteMedia("#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,KEYFORMATURI=\"x\",URI=https://keys.example.top/k\n#EXT-X-FOO:URI=\"https://evil.example.top/a\"\n#EXT-X-PROGRAM-DATE-TIME:2026-01-01\n#EXTINF:5,https://evil.example.top/t\nseg.ts\n", new Uri("https://cdn.example.top/a.m3u8"), links);
Check(!hostile.Contains("example") && !hostile.Contains("FOO") && !hostile.Contains("KEYFORMATURI") && Regex.IsMatch(hostile, @"#EXT-X-KEY:METHOD=AES-128,URI=""\d+\.ts""") && hostile.Contains("#EXTINF:5,\n"), "media playlists keep only rebuilt tags, bare and decoy URIs included");
Reject(() => Hls.RewriteMedia("#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"a\",URI=\"http://192.168.1.1/admin\"\n#EXTINF:5,\nseg.ts\n", new Uri("https://cdn.example.top/a.m3u8"), links), "a media playlist that nests renditions is refused");
Reject(() => Hls.RewriteMedia("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\nhttps://cdn.example.top/b.m3u8\n", new Uri("https://cdn.example.top/a.m3u8"), links), "a media playlist that nests variants is refused");
Reject(() => Hls.RewriteMedia("#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=http://169.254.169.254/latest\n#EXTINF:5,\nseg.ts\n", new Uri("https://cdn.example.top/a.m3u8"), links), "a bare key URI on a private address is refused");
var bare = Hls.RewriteMaster("#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=aud,NAME=\"J\",URI=audio.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=10,AUDIO=aud,URI=\"https://evil.example.top/x\"\nv.m3u8\n", new Uri("https://cdn.example.top/m.m3u8"), links);
Check(!bare.Contains("example") && bare.Contains("GROUP-ID=\"aud\"") && bare.Contains("AUDIO=\"aud\""), "master renditions with bare URIs are relayed and stray attributes dropped");
Check(Hls.Attributes("A=1, B=\"x,\\\"y\", A=2,C=bare").SequenceEqual(new Dictionary<string, string> { ["A"] = "2", ["B"] = "x,\"y", ["C"] = "bare" }), "attribute lists parse the way FFmpeg reads them");
Reject(() => new HlsLinks().Add(new Uri("https://cdn.example.top/" + new string('a', 5000)), false), "overlong stream addresses are refused");
Reject(() => FlixSource.Unpack("eval(function(p,a,c,k,e,d){}('" + string.Join(" ", Enumerable.Repeat("0", 5000)) + "',10,1,'" + new string('w', 2000) + "'.split('|')))"), "packed pages that expand without bound are refused");
Check(!AnimeGgSource.Clean("Hi &lt;img src=x onerror=alert(1)&gt; <b>there</b>").Contains('<'), "encoded markup in scraped text cannot become a tag");
Reject(() => Hls.RewriteMaster("<html>blocked</html>", new Uri("https://cdn.example.top/a.m3u8"), links), "non-HLS response is refused");

foreach (var good in new[] { "https://cdn.example.top/a.m3u8", "http://cdn.example.top:8080/a.ts", "https://1.1.1.1/x" }) { SafeHttp.ValidateOpen(new Uri(good)); Check(true, "open policy allows " + good); }
foreach (var bad in new[] { "https://cdn.example.top:22/x", "ftp://cdn.example.top/x", "https://u:p@cdn.example.top/x", "https://10.1.2.3/x", "https://[::1]/x", "https://169.254.169.254/latest" })
    Reject(() => SafeHttp.ValidateOpen(new Uri(bad)), "open policy refuses " + bad);
await RejectAsync(() => new SafeHttp().OpenAsync(new Uri("https://www.animegg.org/"), false, default, headers: new Dictionary<string, string> { ["Authorization"] = "Bearer x" }), "API tokens are only sent to TMDB");
Check(TmdbCatalog.IsValidKey("0123456789abcdef0123456789abcdef") && TmdbCatalog.IsValidKey("eyJhbGciOiJIUzI1NiJ9.eyJhdWQiOiJ4In0.signature_part") && !TmdbCatalog.IsValidKey("key&api_key=x"), "TMDB keys are validated before use");

var movie = TmdbCatalog.Parse(Json("""{"id":1290938,"title":"South Park: The End of Obesity","release_date":"2024-05-24","overview":"o","poster_path":"/zx.jpg","adult":false,"runtime":51}"""), FilmKind.Movie)!;
Check(movie is { Kind: FilmKind.Movie, Year: 2024, Runtime: 51, Image: "https://image.tmdb.org/t/p/w500/zx.jpg" }, "TMDB movie parses title, year, runtime and poster");
Check(TmdbCatalog.Parse(Json("""{"id":2190,"name":"South Park","first_air_date":"1997-08-13","media_type":"tv","poster_path":"/../evil.jpg","episode_run_time":[22]}"""), null) is { Kind: FilmKind.Tv, Year: 1997, Runtime: 22, Image: null }, "TMDB TV parses from trending and refuses odd image paths");
Check(TmdbCatalog.Parse(Json("""{"id":5,"name":"A Person","media_type":"person"}"""), null) is null, "TMDB people are skipped in mixed search results");
Check(TmdbCatalog.Parse(Json("""{"id":7,"name":"Long","media_type":"tv","episode_run_time":[99999999999]}"""), null) is { Runtime: null }, "TMDB runtimes outside int range are dropped, not thrown");

Check(FlixSource.Slug("South Park: The End of Obesity") == "south-park-the-end-of-obesity" && FlixSource.Slug("Bob's Burgers & Friends") == "bobs-burgers-and-friends", "FlixHQ slugs follow the site's naming");
var watchHtml = """<a href="https://flixhqz.net/watch-movie/south-park-the-end-of-obesity-2024-watch-online/" class="x"></a><a href="https://flixhqz.net/watch-series/south-park-1997-watch-online/"></a><a href="https://flixhqz.net/watch-movie/south-park-bigger-longer-uncut-1999-watch-online/"></a>""";
Check(FlixSource.MatchWatch(watchHtml, movie)?.AbsolutePath == "/watch-movie/south-park-the-end-of-obesity-2024-watch-online/", "flixhqz.net matches a movie by slug and year");
Check(FlixSource.MatchWatch(watchHtml, new Film(2190, FilmKind.Tv, "South Park", 1998, "", null, null, false))?.AbsolutePath == "/watch-series/south-park-1997-watch-online/", "flixhqz.net tolerates a one-year difference");
Check(FlixSource.MatchWatch(watchHtml, movie with { Title = "South Park" }) is null, "flixhqz.net never substitutes a different title");
var classicHtml = """<div class="flw-item"><a href="https://flixhq.ws/movie/south-park-the-end-of-obesity-70928/" title="South Park: The End Of Obesity" class="film-poster-ahref"></a><div class="fd-infor"><span class="fdi-item">2024</span></div><div class="clearfix"></div>""";
Check(FlixSource.MatchClassic(classicHtml, movie)?.AbsolutePath == "/movie/south-park-the-end-of-obesity-70928/" && FlixSource.MatchClassic(classicHtml, movie with { Year = 2010 }) is null, "flixhq.ws matches title and year");
var players = FlixSource.ParsePlayers("""[{"name":"Vidmoly","link":"https://vidmoly.net/embed-x.html"},{"name":"Bad","link":"javascript:alert(1)"},{"name":"VidSrc","link":"https://vidsrc.example/e/1"}]""");
Check(players.Count == 2 && players.OrderBy(p => FlixSource.Rank(p.Name)).First().Name == "Vidmoly", "FlixHQ player list keeps web links in preference order");
Check(FlixSource.ParseListing("""<a class="sv-item active" data-id="https://vidmoly.net/embed-1.html" data-srv="vidmoly">Vidmoly</a><a class="sv-item" data-id="/relative">x</a>""").Single().Name == "vidmoly", "FlixHQ server listing keeps absolute player links");
var packed = """<script>eval(function(p,a,c,k,e,d){return p}('0 1={2:"3://4.5/6/7.8",9:"a"};',36,11,'var|cfg|file|https|cdn|example|hls|master|m3u8|label|HD'.split('|'),0,{}))</script>""";
Check(FlixSource.Unpack(packed).Single() == "var cfg={file:\"https://cdn.example/hls/master.m3u8\",label:\"HD\"};", "packed player scripts unpack as plain text");
Check(FlixSource.FindMedia(packed)?.AbsoluteUri == "https://cdn.example/hls/master.m3u8", "player stream found inside a packed script");
Check(FlixSource.FindMedia("""file:"https://127.0.0.1/x.m3u8" """) is null, "player stream on a private address is ignored");
Check(FlixSource.FindSubtitles("""tracks:[{file:"https:\/\/s.example\/en.vtt",label:"English"},{file:"https://s.example/t.vtt",label:"thumbnails"}]""").Single().Language == "en", "player subtitle tracks parsed, thumbnails skipped");
Check(FlixSource.FindSubtitles("""tracks:[{file:"https://s.example/en.vtt",label:" "}]""").Count == 0, "player subtitle tracks without a label are skipped");
Check(FlixSource.ParseSubtitleIndex("""[{"file":"https://s.example/es.srt","label":"Spanish"},{"src":"https://s.example/x.vtt","label":""}]""").Single().Language == "es", "subtitle index parsed");
Check(FlixSource.Unbase("zz", 36) == 1295 && FlixSource.Unbase("Z", 62) == 61 && FlixSource.Unbase("!", 36) is null, "packer number bases");

var musicSearch = MusicCatalog.ParseSearch("""
{"tracks":[{"id":"155102871061270528","trackId":"155102871061270528","title":"One <b>More</b> Time","artistIds":["153542153123926016"],"artistNames":["Daft Punk"],
  "releaseId":"155102851176075264","artwork":"https://tracks.monochrome.st/proxy/mi/155102851176075264-1A01.jpg","explicit":false,"playable":true,"duration":320357,"isrc":"GBDUW0000053"},
 {"trackId":"155102871061270529","title":"Unplayable","releaseId":"155102851176075264","playable":false},
 {"trackId":"../etc","title":"Bad id","releaseId":"155102851176075264"},
 {"trackId":"155102871061270530","title":"Elsewhere art","releaseId":"155102851176075264","artwork":"https://evil.example/proxy/mi/x.jpg"}],
 "releases":[{"releaseId":"155102851176075264","title":"Discovery","artistIds":["153542153123926016"],"artistNames":["Daft Punk"],"releaseDate":"2001-03-12T00:00:00.000Z","releaseType":"ALBUM","label":"Daft Life"}],
 "artists":[{"artistId":"153542153123926016","name":"Daft Punk","avatar":"https://tracks.monochrome.st/proxy/c/media/153542153123926016-5A04.jpg"}],"users":[{"id":"x"}]}
""");
Check(musicSearch.Tracks.Count == 2 && musicSearch.Tracks[0].Title == "One bMore/b Time" && musicSearch.Tracks[0].Artists.Single().Name == "Daft Punk"
    && musicSearch.Tracks[0].DurationMs == 320357 && musicSearch.Tracks[0].Isrc == "GBDUW0000053", "music search keeps playable tracks with flat artist lists");
Check(musicSearch.Tracks[0].Artwork == "https://apiv2.monochrome.st/default/proxy/mi/155102851176075264-1A01.jpg" && musicSearch.Tracks[1].Artwork is null,
    "music artwork stays on the catalog host, and a cover named at the old address is read as the new one");
Check(MusicCatalog.ParseRelease("""{"releaseId":"155102851176075264","title":"x","artwork":"https://@apiv2.monochrome.st/default/proxy/mi/1.jpg"}""").Artwork == "https://apiv2.monochrome.st/default/proxy/mi/1.jpg"
    && MusicCatalog.ParseRelease("""{"releaseId":"155102851176075264","title":"x","artwork":"https://@tracks.monochrome.st/proxy/mi/1.jpg"}""").Artwork == "https://apiv2.monochrome.st/default/proxy/mi/1.jpg",
    "music artwork address is rebuilt without an empty user info");
foreach (var cover in new[] { "https://apiv2.monochrome.st/proxy/mi/1.jpg", "https://apiv2.monochrome.st/other/proxy/mi/1.jpg", "https://apiv2.monochrome.st/default/proxy/../x.jpg",
    "https://apiv2.monochrome.st/default/proxy/mi/1.jpg?x=1", "https://tracks.monochrome.st/default/proxy/mi/1.jpg", "http://apiv2.monochrome.st/default/proxy/mi/1.jpg",
    "https://evil.example/default/proxy/mi/1.jpg", "https://apiv2.monochrome.st/default/proxy/mi/1.svg" })
    Check(MusicCatalog.CurrentArtwork(cover) is null, "music artwork outside the catalog's proxy path is refused " + cover);
Check(musicSearch.Releases.Single().Date == new DateTime(2001, 3, 12, 0, 0, 0, DateTimeKind.Utc) && musicSearch.Artists.Single().Image is not null, "music search releases and artists");
var musicRelease = MusicCatalog.ParseRelease("""
{"releaseId":"165730834890960896","title":"Box","releaseType":"compilation","artists":[{"artistId":"153542153123926016","name":"Daft Punk"}],
 "tracks":[{"trackId":"165741335931187202","title":"B1","discNumber":2,"trackNumber":1},{"trackId":"165741335931187201","title":"A2","discNumber":1,"trackNumber":2},
  {"trackId":"165741335931187200","title":"A1","discNumber":1,"trackNumber":1,"releaseId":"155102851176075264"},{"trackId":"165741335931187200","title":"Duplicate","discNumber":1,"trackNumber":1}]}
""");
Check(musicRelease.Type == "COMPILATION" && musicRelease.Tracks.Select(t => t.Title).SequenceEqual(["A1", "A2", "B1"]) && musicRelease.Tracks.All(t => t.ReleaseId == "165730834890960896"),
    "music release orders discs and tracks, and its ID overrides a track's own");
var musicArtist = MusicCatalog.ParseArtist("""
{"artistId":"153542153123926016","name":"Daft Punk","bio":"Duo","topTracks":[{"trackId":"287206674229092352","title":"Get Lucky","releaseId":"287206661029617664"}],
 "releases":[{"releaseId":"155102851176075264","title":"Discovery","releaseType":"ALBUM"}],"albums":[{"releaseId":"155102851176075264","title":"Discovery","releaseType":"ALBUM"}],
 "singles":[{"releaseId":"287206661029617664","title":"Get Lucky","releaseType":"SINGLE"}]}
""");
Check(musicArtist.Releases.Count == 2 && musicArtist.TopTracks.Single().Title == "Get Lucky" && musicArtist.Bio == "Duo", "music artist merges release lists without duplicates");
Reject(() => MusicCatalog.ParseRelease("[]"), "music release must be an object");
Reject(() => MusicCatalog.ParseArtist("""{"artistId":"1","name":"x"}"""), "music artist with an invalid ID is rejected");
foreach (var id in new[] { "../x", "1e9", "123", "https://evil.example/1", "155102871061270528/../1", "" }) Reject(() => MusicCatalog.ValidateId(id), "invalid music ID " + id);
Check(MusicCatalog.ParseApi("")!.AbsoluteUri == MusicCatalog.DefaultApi && MusicCatalog.ParseApi(" https://Mirror.Example.org ")!.AbsoluteUri == "https://mirror.example.org/", "music API address default and normalisation");
Check(MusicCatalog.ParseApi("https://tracks.monochrome.st")!.AbsoluteUri == MusicCatalog.DefaultApi && MusicCatalog.ParseApi("https://tracks.monochrome.st/")!.AbsoluteUri == MusicCatalog.DefaultApi,
    "the catalog's old address, saved in a setting, means the new default");
Check(MusicCatalog.ParseApi("https://Mirror.Example.org/api/v2")!.AbsoluteUri == "https://mirror.example.org/api/v2/" && MusicCatalog.ParseApi("https://apiv2.monochrome.st/default")!.AbsoluteUri == MusicCatalog.DefaultApi,
    "a catalog address may carry a path, which always ends in a slash");
foreach (var api in new[] { "http://apiv2.monochrome.st/default/", "https://apiv2.monochrome.st:8443/default/", "https://user@apiv2.monochrome.st/default/", "https://1.1.1.1", "https://tracks.monochrome.st/?x=1",
    "https://localhost", "file:///etc/passwd", "https://mirror.example.org/a%2F..%2Fb/", "https://mirror.example.org/.hidden/", "https://mirror.example.org/a b/", "https://mirror.example.org/a/b/c/d/e/",
    "https://mirror.example.org/default/#x" })
    Check(MusicCatalog.ParseApi(api) is null, "unsafe music API address rejected " + api);
Check(MusicCatalog.StreamUri("155102871061270528").AbsoluteUri == "https://apiv2.monochrome.st/default/track/155102871061270528" && SafeHttp.Allowed(MusicCatalog.StreamUri("155102871061270528"), true), "music stream address is a known site");
Check(!SafeHttp.Allowed(new Uri("http://apiv2.monochrome.st/default/track/155102871061270528"), true) && !SafeHttp.Allowed(new Uri("https://apiv2.monochrome.st.evil.example/default/track/1"), true)
    && !SafeHttp.Allowed(new Uri("https://tracks.monochrome.st/track/155102871061270528"), true), "music host match is exact and https only, and the old host is no longer asked");
foreach (var id in new[] { "dz0", "dz", "DZ1", "dz1234567890123456", "dz-1", "dz1/../2", "xdz1" }) Reject(() => MusicCatalog.ValidateId(id), "invalid Deezer ID " + id);
Check(MusicCatalog.IsId("dz3135553") && !MusicCatalog.IsMonochrome("dz3135553") && MusicCatalog.IsMonochrome("155102871061270528"), "Deezer IDs sit beside the catalog's own");
Reject(() => MusicCatalog.StreamUri("dz3135553"), "a Deezer song has no catalog stream of its own");
Check(MusicCatalog.IsStream(MusicCatalog.StreamUri("155102871061270528")) && !MusicCatalog.IsStream(new Uri("https://apiv2.monochrome.st/default/track/dz1"))
    && !MusicCatalog.IsStream(new Uri("https://apiv2.monochrome.st/default/track/155102871061270528?x=1")) && !MusicCatalog.IsStream(new Uri("https://evil.example/default/track/155102871061270528"))
    && !MusicCatalog.IsStream(new Uri("https://apiv2.monochrome.st/track/155102871061270528")) && !MusicCatalog.IsStream(new Uri("https://tracks.monochrome.st/track/155102871061270528")),
    "only the catalog's own FLAC address counts as a catalog stream");
var deezerSearch = Deezer.ParseSearch("""
{"tracks":{"data":[{"id":3135553,"readable":true,"title":"One <i>More</i> Time","duration":320,"explicit_lyrics":false,"md5_image":"5718f7c81c27e0b2417e2a4c45224f8a",
   "artist":{"id":27,"name":"Daft Punk"},"album":{"id":302127,"title":"Discovery","md5_image":"5718f7c81c27e0b2417e2a4c45224f8a"}},
  {"id":"3135554","title":"String id","album":{"id":302127}},{"id":1000000000000000,"title":"Too long","album":{"id":302127}},{"id":-1,"title":"Negative","album":{"id":302127}},{"id":3135555,"title":"No album"}],"total":4},
 "albums":{"data":[{"id":302127,"title":"Discovery","md5_image":"../../evil","record_type":"compile","artist":{"id":27,"name":"Daft Punk"}}]},
 "artists":{"data":[{"id":27,"name":"Daft Punk","picture_xl":"https://cdn-images.dzcdn.net/images/artist/638e69b9caaf9f9f3f8826febea7b543/1000x1000-000000-80-0-0.jpg"},
  {"id":28,"name":"Elsewhere","picture_xl":"https://evil.example/images/artist/638e69b9caaf9f9f3f8826febea7b543/1.jpg"}]}}
""");
Check(deezerSearch.Tracks.Single() is { Id: "dz3135553", ReleaseId: "dz302127", Title: "One iMore/i Time", DurationMs: 320000 } t && t.Artists.Single() == new MusicArtistRef("dz27", "Daft Punk")
    && t.Artwork == "https://cdn-images.dzcdn.net/images/cover/5718f7c81c27e0b2417e2a4c45224f8a/1000x1000-000000-80-0-0.jpg", "Deezer search tracks get prefixed IDs, seconds and rebuilt covers");
Check(deezerSearch.Releases.Single() is { Id: "dz302127", Type: "COMPILATION", Artwork: null } && deezerSearch.Artists.Count == 2
    && deezerSearch.Artists[0].Image!.StartsWith("https://cdn-images.dzcdn.net/images/artist/638e69b9", StringComparison.Ordinal) && deezerSearch.Artists[1].Image is null,
    "Deezer covers come only from its image host, built from a plain hash");
var deezerRelease = Deezer.ParseRelease("""
{"album":{"id":302127,"title":"Discovery","md5_image":"5718f7c81c27e0b2417e2a4c45224f8a","label":"Daft Life","nb_tracks":3,"release_date":"2001-03-07","record_type":"album",
  "contributors":[{"id":27,"name":"Daft Punk","role":"Main"},{"id":99,"name":"Guest","role":"Featured"}],"artist":{"id":27,"name":"Daft Punk"},
  "tracks":{"data":[{"id":1,"title":"Embedded","artist":{"id":27,"name":"Daft Punk"}}]}},
 "tracks":{"data":[{"id":3135556,"title":"Harder, Better, Faster, Stronger","isrc":"GBDUW0000059","duration":226,"track_position":4,"disk_number":1,"explicit_lyrics":true,"artist":{"id":27,"name":"Daft Punk"}},
  {"id":3135553,"title":"One More Time","isrc":"bad","duration":320,"track_position":1,"disk_number":1,"artist":{"id":27,"name":"Daft Punk"}}]}}
""");
Check(deezerRelease is { Id: "dz302127", Label: "Daft Life", TrackCount: 3 } && deezerRelease.Date == new DateTime(2001, 3, 7, 0, 0, 0, DateTimeKind.Utc)
    && deezerRelease.Artists.Select(a => a.Id).SequenceEqual(["dz27"]) && deezerRelease.Tracks.Select(t => t.Title).SequenceEqual(["One More Time", "Harder, Better, Faster, Stronger"])
    && deezerRelease.Tracks.All(t => t.ReleaseId == "dz302127" && t.Artwork == deezerRelease.Artwork) && deezerRelease.Tracks[1] is { Isrc: "GBDUW0000059", Explicit: true, Number: 4 }
    && deezerRelease.Tracks[0].Isrc is null, "Deezer release takes its full track list, ordered, main artists only, ISRCs checked");
var deezerArtist = Deezer.ParseArtist("""
{"artist":{"id":27,"name":"Daft Punk"},"top":{"data":[{"id":67238733,"title":"Lose Yourself to Dance","duration":353,"contributors":[{"id":27,"name":"Daft Punk"},{"id":103,"name":"Pharrell Williams"}],
  "artist":{"id":27,"name":"Daft Punk"},"album":{"id":6575789,"md5_image":"311bba0fc112d15f72c8b5a65f0456c1"}}]},
 "albums":{"data":[{"id":302127,"title":"Discovery","record_type":"album"},{"id":302127,"title":"Twice"},{"id":7,"title":"One More Time","record_type":"single"}]}}
""");
Check(deezerArtist.TopTracks.Single().Artists.Select(a => a.Name).SequenceEqual(["Daft Punk", "Pharrell Williams"]) && deezerArtist.Releases.Count == 2
    && deezerArtist.Releases.All(r => r.Artists.Single().Id == "dz27") && deezerArtist.Releases[1].Type == "SINGLE", "Deezer artist page: top tracks credit everyone, albums credit the artist");
Reject(() => Deezer.ParseArtist("""{"artist":{"id":"27","name":"x"}}"""), "Deezer artist without a numeric ID is rejected");
Reject(() => Deezer.ParseRelease("[]"), "Deezer release must be an object");
Check(MusicPaths.Album("/music", deezerRelease with { Id = "dz7" }, edition: true).EndsWith("Discovery (2001) [dz7]", StringComparison.Ordinal), "a short Deezer album ID still names a second edition");
var linkRoot = Path.Combine(Path.GetTempPath(), "streamfin-links-" + Guid.NewGuid().ToString("N"));
try
{
    Directory.CreateDirectory(Path.Combine(linkRoot, "lib"));
    Directory.CreateDirectory(Path.Combine(linkRoot, "elsewhere"));
    Directory.CreateSymbolicLink(Path.Combine(linkRoot, "lib", "Daft Punk"), Path.Combine(linkRoot, "elsewhere"));
    Directory.CreateDirectory(Path.Combine(linkRoot, "lib", "Queen", "Jazz (1978)"));
    Check(Throws(() => MusicPaths.RefuseLinks(Path.Combine(linkRoot, "lib"), Path.Combine(linkRoot, "lib", "Daft Punk", "Discovery (2001)"))) is ProviderException
        && Throws(() => MusicPaths.RefuseLinks(Path.Combine(linkRoot, "lib"), Path.Combine(linkRoot, "lib", "Queen", "Jazz (1978)"))) is null,
        "an album is never saved through a linked folder below the library root");
    Check(MusicPaths.Temporary("/music/a/01 x.flac") is var first && first != MusicPaths.Temporary("/music/a/01 x.flac") && first.StartsWith("/music/a/.streamfin-", StringComparison.Ordinal),
        "temporary files get unguessable names next to the song");
}
finally { if (Directory.Exists(linkRoot)) Directory.Delete(linkRoot, true); }
Deezer.Check("""{"data":[]}""");
Check(Throws(() => Deezer.Check("""{"error":{"type":"Exception","message":"Quota limit exceeded","code":4}}""")) is RateLimitedException
    && Throws(() => Deezer.Check("""{"error":{"code":800}}""")) is SourceStatusException { Status: 404 }
    && Throws(() => Deezer.Check("""{"error":{"code":700}}""")) is SourceStatusException { Status: 503 }
    && Throws(() => Deezer.Check("""{"error":{"type":"InvalidQueryException","code":600}}""")) is SourceStatusException { Status: 400 }
    && Throws(() => Deezer.Check("""{"error":"odd"}""")) is SourceStatusException { Status: 400 } && Throws(() => Deezer.Check("[1]")) is SourceStatusException,
    "Deezer errors sent as HTTP 200 become rate limits, missing items and outages");
var deezerSong = deezerRelease.Tracks[1];
var monoTwin = new MusicTrack("155102871061270535", "Harder, Better, Faster, Stronger", [new("153542153123926016", "Daft Punk")], "155102851176075264", null, 224693, "GBDUW0000059", false, 1, 4);
Check(MusicCatalog.Twin(deezerSong, [deezerSong, monoTwin with { Id = "155102871061270536", Isrc = "XXX000000000" }, monoTwin])?.Id == monoTwin.Id, "a Deezer song finds the catalog's copy by ISRC first");
Check(MusicCatalog.Twin(deezerSong with { Isrc = null }, [monoTwin with { Isrc = null, Title = "Harder Better Faster Stronger" }, monoTwin with { Id = "155102871061270537", Isrc = null, Explicit = true }])?.Id == "155102871061270537"
    && MusicCatalog.Twin(deezerSong with { Isrc = null }, [monoTwin with { Isrc = null, DurationMs = 230000 }]) is null
    && MusicCatalog.Twin(deezerSong with { Isrc = null }, [monoTwin with { Isrc = null, Artists = [new("153542153123926017", "Thomas Bangalter")] }]) is null
    && MusicCatalog.Twin(deezerSong, [deezerSong]) is null, "without an ISRC the copy must match title, artist and length, and be the catalog's own");
Check(SafeHttp.Allowed(new Uri("https://api.deezer.com/search?q=x"), false) && SafeHttp.Allowed(new Uri(deezerSearch.Tracks[0].Artwork!), false)
    && !SafeHttp.Allowed(new Uri("https://e-cdns-images.dzcdn.net.evil.example/x.jpg"), false), "Deezer's API and image host are known sites");
Check(MusicChannel.ParseTrackId("track/in-search/155102851176075264/155102871061270528") == ("155102851176075264", "155102871061270528")
    && MusicChannel.ParseTrackId("track/hit/155102851176075264/../x") is null && MusicChannel.ParseTrackId("album/search/155102851176075264") is null, "music track item IDs");
var explicitTrack = new MusicTrack("154008128176787456", "Not Like Us", [new("153540612384100352", "Kendrick Lamar")], "154007968545771520", null, 274192, "USUG12400910", true, 1, 1);
var cleanTrack = explicitTrack with { Id = "154008124628406272", ReleaseId = "154007968143118336", Isrc = "USUG12408506", Explicit = false };
var otherClean = cleanTrack with { Id = "154008124628406273", Title = "luther", DurationMs = 177598 };
Check(MusicCatalog.WithoutCleanCopies([cleanTrack, explicitTrack, otherClean]).Select(t => t.Id).SequenceEqual([explicitTrack.Id, otherClean.Id]),
    "clean copies give way to the explicit recording, clean-only songs stay");
Check(MusicCatalog.WithoutCleanCopies([explicitTrack, explicitTrack with { Id = "154008128176787457", ReleaseId = "154007968545771521" }]).Count == 1, "a recording on two releases is listed once");
Check(MusicCatalog.SameSong(explicitTrack, cleanTrack with { Title = "Not Like Us (Clean)", DurationMs = 275000 })
    && !MusicCatalog.SameSong(explicitTrack, cleanTrack with { DurationMs = 280000 })
    && !MusicCatalog.SameSong(explicitTrack, cleanTrack with { Artists = [new("153540612384100353", "Someone Else")] }), "explicit twins match on title, artists and length");
var song = new MusicTrack("155102871061270528", "Song", [new("155102851176075265", "Artist")], "155102851176075264", null, 200000, null, true, 1, 1);
var syncedLyrics = MusicLyrics.Parse("""
    [{"id": 2, "trackName": "Song (Live)", "artistName": "Artist", "albumName": "Live", "duration": 260.0, "instrumental": false, "plainLyrics": "Other words", "syncedLyrics": null}, {"id": 1, "trackName": "Song", "artistName": "Artist", "albumName": "Album", "duration": 200.0, "instrumental": false, "plainLyrics": "First line here\n\nSecond verse line\nThird line", "syncedLyrics": "[ar:Artist]\n[00:01.50] First line here\n[00:04.00]\n[00:05.25][01:05.25] Second verse line\n[1:10.3] Third line"}, {"id": 3, "trackName": "Song", "artistName": "Artist", "albumName": "Album", "duration": 200.0, "instrumental": true, "plainLyrics": null, "syncedLyrics": null}]
    """, song, "Album")!;
Check(syncedLyrics.Metadata.IsSynced == true && syncedLyrics.Lyrics.Select(l => (l.Text, l.Start)).SequenceEqual(new (string, long?)[] {
        ("First line here", 15_000_000), ("", 40_000_000), ("Second verse line", 52_500_000), ("Second verse line", 652_500_000), ("Third line", 703_000_000) }), "lyrics: synced LRC with repeated stamps, tags skipped, a live cut of another length ignored");
var plainLyrics = MusicLyrics.Parse("""{"duration":201,"plainLyrics":"\n<b>One</b>\n\nTwo\n\n","syncedLyrics":null}""", song, "Album")!;
Check(plainLyrics.Metadata.IsSynced == false && plainLyrics.Lyrics.Select(l => l.Text).SequenceEqual(["bOne/b", "", "Two"]) && plainLyrics.Lyrics.All(l => l.Start is null),
    "lyrics: plain text keeps verse breaks, trims padding and drops markup");
Check(MusicLyrics.Parse("""{"duration":200,"instrumental":true}""", song, "Album") is null && MusicLyrics.Parse("[]", song, "Album") is null
    && MusicLyrics.Parse("""{"duration":250,"plainLyrics":"x"}""", song, "Album") is null, "lyrics: instrumentals, empty results and other lengths give none");
static byte[] Flac(params string[] tags)
{
    static byte[] Field(string text) => [.. BitConverter.GetBytes(Encoding.UTF8.GetByteCount(text)), .. Encoding.UTF8.GetBytes(text)];
    byte[] comments = [.. Field("vendor"), .. BitConverter.GetBytes(tags.Length), .. tags.SelectMany(Field)];
    return [.. "fLaC"u8, 0, 0, 0, 34, .. new byte[34], 0x84, (byte)(comments.Length >> 16), (byte)(comments.Length >> 8), (byte)comments.Length, .. comments];
}
var gain = MusicGain.Parse(Flac("TITLE=Song", "REPLAYGAIN_TRACK_GAIN=-5.83 dB", "replaygain_album_gain=-6.83", "REPLAYGAIN_TRACK_PEAK=0.979767", "REPLAYGAIN_ALBUM_PEAK=1.0"));
Check(gain == new ReplayGain(-5.83, -6.83, 0.979767, 1.0), "ReplayGain tags are read from the FLAC Vorbis comment");
var truncated = Flac("REPLAYGAIN_TRACK_GAIN=-5.83 dB");
Check(MusicGain.Parse(Flac("TITLE=Song")) is null && MusicGain.Parse(truncated[..^4]) is null && MusicGain.Parse(Flac("REPLAYGAIN_TRACK_GAIN=999 dB")) is null
    && MusicGain.Parse("ID3x"u8) is null, "ReplayGain: untagged, cut short, absurd values and non-FLAC give none");
byte[] flacHead = [.. "fLaC"u8, 0, 0, 0, 34], mp4Head = [0, 0, 0, 24, .. "ftypdash"u8];
{
    var now = DateTime.UtcNow;
    var favourites = new HashSet<string> { "fav" };
    var gone = new[] { ("fav", now.AddDays(-30)), ("old", now.AddDays(-2)), ("new", now) }.OrderBy(e => MusicCache.Order(e.Item1, e.Item2, favourites)).Select(e => e.Item1).ToArray();
    Check(gone.SequenceEqual(["old", "new", "fav"]), "favourites kept ready make room only after every other song");
}
Check(MusicCache.Looks(flacHead, "flac") && MusicCache.Looks(mp4Head, "m4a") && !MusicCache.Looks("<html>  "u8, "flac")
    && !MusicCache.Looks("<html>  "u8, "m4a") && !MusicCache.Looks(flacHead, "m4a") && !MusicCache.Looks(flacHead, "exe"), "the song cache keeps only real FLAC or MP4 files");
var songRoot = Path.Combine(Path.GetTempPath(), "streamfin-songs-" + Guid.NewGuid().ToString("N"));
try
{
    Directory.CreateDirectory(songRoot);
    foreach (var name in new[] { "155102871061270528.m4a", "155102871061270528.flac", "155102871061270529.m4a", "155102871061270530.exe", "..flac", "155102871061270531.flac.part" })
        File.WriteAllText(Path.Combine(songRoot, name), "x");
    var diskCache = new MusicCache(new SafeHttp(), Microsoft.Extensions.Logging.Abstractions.NullLogger<MusicCache>.Instance, songRoot);
    Check(diskCache.Kept("155102871061270528") == "flac" && diskCache.Kept("155102871061270529") == "m4a" && diskCache.Kept("155102871061270530") is null
        && !File.Exists(Path.Combine(songRoot, "155102871061270528.m4a")) && !File.Exists(Path.Combine(songRoot, "155102871061270531.flac.part"))
        && MusicCache.Container("155102871061270529") == "m4a", "the song cache reads both formats back, a FLAC replaces a lossy copy, other files are ignored");
    using (diskCache.OpenComplete("155102871061270529", "flac")) Check(diskCache.OpenComplete("155102871061270529", "flac") is null, "a lossy copy is never handed out as FLAC");
    var audio = new byte[4096];
    mp4Head.CopyTo(audio);
    var keptSize = await diskCache.KeepAsync("dz3129407", "m4a", (part, _) => File.WriteAllBytesAsync(part, audio), default);
    Check(keptSize == 4096 && diskCache.Kept("dz3129407") == "m4a" && File.Exists(Path.Combine(songRoot, "dz3129407.m4a")) && !Directory.EnumerateFiles(Path.Combine(songRoot, "incoming")).Any()
        && await diskCache.KeepAsync("dz3129407", "m4a", (_, _) => throw new Exception("fetched twice"), default) == 4096, "a song yt-dlp fetched is checked, kept and not fetched again");
    await RejectAsync(() => diskCache.KeepAsync("dz3129408", "m4a", (part, _) => File.WriteAllTextAsync(part, "<html>Sign in to confirm</html>"), default), "a download that is not audio is refused");
    await RejectAsync(() => diskCache.KeepAsync("dz3129409", "m4a", (_, _) => Task.CompletedTask, default), "a download that wrote nothing is refused");
    await RejectAsync(() => diskCache.KeepAsync("dz3129410", "m4a", (part, _) => { File.WriteAllBytes(part, audio); throw new ToolFailedException("YouTube could not find this song."); }, default), "a failed yt-dlp run is reported");
    await RejectAsync(() => diskCache.KeepAsync("../../etc/x", "m4a", (part, _) => File.WriteAllBytesAsync(part, audio), default), "a song id that is not one never names a file");
    await RejectAsync(() => diskCache.KeepAsync("dz3129411", "exe", (part, _) => File.WriteAllBytesAsync(part, audio), default), "only known formats are kept");
    Check(diskCache.Kept("dz3129408") is null && diskCache.Kept("dz3129410") is null && !Directory.EnumerateFiles(songRoot, "*", SearchOption.AllDirectories).Any(f => f.Contains("incoming") || f.EndsWith(".part")),
        "nothing is left behind by a failed download");
}
finally { if (Directory.Exists(songRoot)) Directory.Delete(songRoot, true); }
Check(SafeHttp.Allowed(new Uri("https://rr2---sn-qpbpu8-c0qr.googlevideo.com/videoplayback?expire=1"), true)
    && !SafeHttp.Allowed(new Uri("https://rr2---sn-qpbpu8-c0qr.googlevideo.com/videoplayback"), false)
    && !SafeHttp.Allowed(new Uri("http://rr2.googlevideo.com/videoplayback"), true) && !SafeHttp.Allowed(new Uri("https://googlevideo.com.evil.example/x"), true)
    && !SafeHttp.Allowed(new Uri("https://rr2.googlevideo.com:8443/x"), true), "YouTube audio is fetched only over https from its own hosts");
Check(!SafeHttp.Allowed(new Uri("https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp_linux"), true)
    && !SafeHttp.Allowed(new Uri("https://release-assets.githubusercontent.com/x"), false), "GitHub is reachable only for the tool download");
Check(MusicAudio.IsAudioAddress(new Uri("https://rr1---sn-x.googlevideo.com/videoplayback?itag=140")) && !MusicAudio.IsAudioAddress(new Uri("https://www.youtube.com/watch?v=x"))
    && !MusicAudio.IsAudioAddress(new Uri("file:///etc/passwd")), "a YouTube audio address must be on googlevideo");
var sums = "e51e69e89489f199530f13d32a4342da3ddb2cf34842f364603a066db05afbf3  yt-dlp\nf5389d3698ecde4ef06f4e6b1ce0294fe9ac1396228c8990b8d3416d6d177a7d  yt-dlp_linux\nbad  yt-dlp_linux_aarch64\n";
Check(YtDlp.Expected(sums, "yt-dlp_linux") == "f5389d3698ecde4ef06f4e6b1ce0294fe9ac1396228c8990b8d3416d6d177a7d" && YtDlp.Expected(sums, "yt-dlp_linux_aarch64") is null
    && YtDlp.Expected(sums, "yt-dlp_linux.exe") is null && YtDlp.Expected("E890975BC2549807BBCC0B584FFAFDA72CC7C93349DD99C80483DD784F6C4609 *deno.zip", "deno.zip") == "e890975bc2549807bbcc0b584ffafda72cc7c93349dd99c80483dd784f6c4609",
    "tool checksums are read for exactly the file asked for");
var search = YtDlp.SearchArguments("/data/bin/deno", "-o /tmp/x\n --exec rm");
Check(search[^2] == "--" && search[^1].StartsWith("ytsearch8:-o /tmp/x", StringComparison.Ordinal) && !search[^1].Contains('\n') && search.Contains("--ignore-config")
    && search.Contains("--no-plugin-dirs") && search[search.IndexOf("--js-runtimes") + 1] == "deno:/data/bin/deno", "yt-dlp search text stays one argument after --");
Check(YtDlp.AudioArguments("/d", "JhulBGMA7G4")[^1] == "https://www.youtube.com/watch?v=JhulBGMA7G4", "yt-dlp is asked for one video's audio");
Reject(() => YtDlp.AudioArguments("/d", "--exec=x;rm"), "a YouTube video ID that is not one is refused");
var zipRoot = Path.Combine(Path.GetTempPath(), "streamfin-zip-" + Guid.NewGuid().ToString("N"));
try
{
    Directory.CreateDirectory(zipRoot);
    string MakeZip(string name, params (string Path, int Mode)[] entries)
    {
        var path = Path.Combine(zipRoot, name + ".zip");
        using var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create);
        foreach (var (entryPath, mode) in entries)
        {
            var entry = zip.CreateEntry(entryPath);
            entry.ExternalAttributes = mode << 16;
            if (!entryPath.EndsWith('/')) using (var w = new StreamWriter(entry.Open())) w.Write("#!" + entryPath);
        }
        return path;
    }
    var good = MakeZip("good", ("_internal/", 0x41ED), ("_internal/lib.so", 0x81ED), ("_internal/data.txt", 0x81A4), ("yt-dlp_linux", 0x81ED));
    var into = Path.Combine(zipRoot, "good");
    Directory.CreateDirectory(into);
    await YtDlp.UnpackAsync(good, into, "yt-dlp_linux", default);
    Check(File.Exists(Path.Combine(into, "yt-dlp")) && !File.Exists(Path.Combine(into, "yt-dlp_linux")) && File.Exists(Path.Combine(into, "_internal", "lib.so"))
        && (OperatingSystem.IsWindows() || File.GetUnixFileMode(Path.Combine(into, "yt-dlp")).HasFlag(UnixFileMode.UserExecute) && !File.GetUnixFileMode(Path.Combine(into, "_internal", "data.txt")).HasFlag(UnixFileMode.UserExecute)
        && !File.GetUnixFileMode(Path.Combine(into, "yt-dlp")).HasFlag(UnixFileMode.OtherRead)), "the yt-dlp folder unpacks with only its programs runnable and nothing for other users");
    var bad = new (string Name, (string, int)[] Entries)[]
    {
        ("climb", [("yt-dlp_linux", 0x81ED), ("../escaped", 0x81A4)]),
        ("inner climb", [("yt-dlp_linux", 0x81ED), ("_internal/../../escaped", 0x81A4)]),
        ("absolute", [("yt-dlp_linux", 0x81ED), ("/tmp/escaped", 0x81A4)]),
        ("backslash", [("yt-dlp_linux", 0x81ED), ("..\\escaped", 0x81A4)]),
        ("link", [("yt-dlp_linux", 0x81ED), ("_internal/link", 0xA1FF)]),
        ("device", [("yt-dlp_linux", 0x81ED), ("_internal/dev", 0x21A4)]),
        ("dot", [("yt-dlp_linux", 0x81ED), ("./x", 0x81A4)]),
        ("missing program", [("_internal/lib.so", 0x81ED)]),
        ("twice", [("yt-dlp_linux", 0x81ED), ("yt-dlp_linux", 0x81ED)]),
    };
    foreach (var (name, entries) in bad)
    {
        var folder = Path.Combine(zipRoot, "out-" + name.Replace(' ', '-'));
        Directory.CreateDirectory(folder);
        var zipPath = MakeZip(name.Replace(' ', '-'), entries);
        try { await YtDlp.UnpackAsync(zipPath, folder, "yt-dlp_linux", default); throw new Exception("FAIL: an unsafe yt-dlp download is refused: " + name); }
        catch (Exception ex) when (ex is ProviderException or IOException) { Check(!File.Exists(Path.Combine(zipRoot, "escaped")) && !File.Exists("/tmp/escaped"), "an unsafe yt-dlp download is refused: " + name); }
    }
}
finally { if (Directory.Exists(zipRoot)) Directory.Delete(zipRoot, true); }
var download = YtDlp.DownloadArguments("/d", "JhulBGMA7G4", "dz1.m4a");
Check(download[^2] == "--" && download[^1] == "https://www.youtube.com/watch?v=JhulBGMA7G4" && download[download.IndexOf("-o") + 1] == "dz1.m4a"
    && download.Contains("--no-part") && download[download.IndexOf("--fixup") + 1] == "never" && download.Contains("--ignore-config"), "yt-dlp writes one song to exactly the file it is given");
Reject(() => YtDlp.DownloadArguments("/d", "-o/etc/x--", "dz1.m4a"), "a YouTube video ID that is not one is never downloaded");
foreach (var name in new[] { "/data/x.m4a", "~/x.m4a", "$HOME.m4a", "%(title)s.m4a", "../x.m4a", ".m4a", "-o.m4a", "" })
    Reject(() => YtDlp.DownloadArguments("/d", "JhulBGMA7G4", name), "yt-dlp is only given a plain file name: " + name);
foreach (var good in new[] { "http://gluetun:8888", "http://streamfin:s3cr3t@gluetun:8888", "socks5://10.0.0.2:1080", "socks5h://u:p@vpn.local:1080/", "http://[fd00::2]:8888" })
    Check(YtDlp.Proxy(" " + good + " ") == good, "a YouTube proxy is accepted: " + YtDlp.Redact(good));
foreach (var bad in new[] { "gluetun:8888", "https://gluetun:8888", "file:///etc/passwd", "http://gluetun", "http://gluetun:8888/path", "http://gluetun:8888?x=1", "http://a b:8888", "http://gluetun:8888\n--exec=rm", "--exec=rm", "http://u:p@:8888", "ftp://x:21" })
    Reject(() => YtDlp.Proxy(bad), "a YouTube proxy that is not one is refused: " + YtDlp.Redact(bad).Replace("\n", "\\n"));
Check(YtDlp.OneVideo("ERROR: [youtube] 7z3kVCiGfhk: Sign in to confirm your age. This video may be inappropriate for some users.") && YtDlp.OneVideo("ERROR: [youtube] x: Video unavailable")
    && !YtDlp.OneVideo("ERROR: [youtube] x: Sign in to confirm you’re not a bot. This helps protect our community.") && !YtDlp.OneVideo("ERROR: Unable to connect to proxy"),
    "an age gate or a removed video fails one song, a block on the server counts against YouTube");
Check(YtDlp.ProxyConfig(" http://u:p@gluetun:8888 ") == "--proxy \"http://u:p@gluetun:8888\"\n", "the proxy reaches yt-dlp as one quoted value in its own file");
Reject(() => YtDlp.ProxyConfig("http://gluetun:8888\" --exec \"rm"), "a proxy cannot add options to yt-dlp's file");
Check(YtDlp.Redact("ERROR: Unable to connect to proxy http://streamfin:s3cr3t@gluetun:8888") == "ERROR: Unable to connect to proxy http://***@gluetun:8888"
    && YtDlp.Redact("socks5://u:p@h:1 and http://x:y@z:2") == "socks5://***@h:1 and http://***@z:2", "a proxy password never reaches a message");
var hbfs = new MusicTrack("155102871061270528", "Harder, Better, Faster, Stronger", [new("155102851176075265", "Daft Punk")], "155102851176075264", null, 224693, null, false, 1, 4);
var hits = MusicAudio.ParseSearch("""
    {"entries":[
      {"id":"gAjR4_CbPpQ","title":"Daft Punk - Harder, Better, Faster, Stronger (Official Video)","channel":"Daft Punk","duration":223},
      {"id":"x84m3YyO2oU","title":"Daft Punk - Harder Better Faster Stronger (Official Live Video 2007)","channel":"Daft Punk","duration":225},
      {"id":"K2cYWfq--Nw","title":"Daft Hands - Harder, Better, Faster, Stronger","channel":"Fr. Eckle Studios","duration":225},
      {"id":"JhulBGMA7G4","title":"Harder, Better, Faster, Stronger","channel":"Daft Punk - Topic","duration":226},
      {"id":"VeauURD-qLk","title":"Daft Punk Greatest Hits","channel":"Music EDM","duration":4275},
      {"id":"bad id","title":"x","duration":224},
      {"id":"yydNF8tuVmU","title":"Daft Punk - Harder, Better, Faster, Stronger (Official Audio)","channel":"Daft Punk","duration":"225"}
    ]}
    """);
Check(hits.Count == 6 && hits.Single(h => h.Id == "yydNF8tuVmU").Duration is null, "YouTube search results are read, with bad IDs and odd durations dropped");
Check(MusicAudio.Best(hits, hbfs)?.Id == "JhulBGMA7G4", "the artist's Topic upload wins over videos, live versions and covers");
Check(MusicAudio.Best(hits.Where(h => h.Id != "JhulBGMA7G4").ToList(), hbfs)?.Id == "gAjR4_CbPpQ", "without one, the artist's own upload of the right length is chosen");
Check(MusicAudio.Best([new("x84m3YyO2oU", "Daft Punk - Harder Better Faster Stronger (Live)", "Daft Punk", 225)], hbfs) is null, "a live version is not taken for the studio recording");
Check(MusicAudio.Best([new("x84m3YyO2oU", "Harder, Better, Faster, Stronger (Live)", "Daft Punk - Topic", 225)], hbfs with { Title = "Harder, Better, Faster, Stronger (Live)" })?.Id == "x84m3YyO2oU",
    "a live recording matches its live upload");
Check(MusicAudio.Best([new("JhulBGMA7G4", "Harder, Better, Faster, Stronger", "Daft Punk - Topic", 232)], hbfs) is null
    && MusicAudio.Best([new("JhulBGMA7G4", "Daft Punk - Harder, Better, Faster, Stronger", "Some Fan", 229)], hbfs) is null
    && MusicAudio.Best([new("JhulBGMA7G4", "Harder, Better, Faster, Stronger", "Daft Punk - Topic", 230)], hbfs)?.Id == "JhulBGMA7G4",
    "a copy more than 6 s off is not the same recording, nor someone else's more than 3 s off; the artist's own may be up to 6 s off");
Check(MusicAudio.Best([new("JhulBGMA7G4", "Something Else", "Daft Punk - Topic", 225)], hbfs) is null, "another song of the same length is not taken");
Check(MusicAudio.Best([new("K2cYWfq--Nw", "Daft Hands - Harder, Better, Faster, Stronger", "Fr. Eckle Studios", 225)], hbfs) is null, "an upload that names neither the artist nor their channel is not taken");
Check(MusicAudio.Bare("Where Is My Mind? - 2007 Remaster") == "Where Is My Mind?" && MusicAudio.Bare("Common People - Full Length Version") == "Common People"
    && MusicAudio.Bare("Help! (Remastered 2009)") == "Help!" && MusicAudio.Bare("Song 2 - 2012 Remaster") == "Song 2" && MusicAudio.Bare("Paint It, Black - Mono Version") == "Paint It, Black"
    && MusicAudio.Bare("Hurt - Live") == "Hurt - Live" && MusicAudio.Bare("Song (Acoustic Version)") == "Song (Acoustic Version)" && MusicAudio.Bare("One (Remix Edit)") == "One (Remix Edit)"
    && MusicAudio.Bare("Love Will Tear Us Apart - Pennine Version") == "Love Will Tear Us Apart" && MusicAudio.Bare("Version") == "Version" && MusicAudio.Bare("Demo - 2011 Remaster (Demo)") == "Demo - 2011 Remaster (Demo)",
    "a title loses its edition (remaster, mono, full length) for YouTube, never a live, acoustic, remix or demo version");
var mind = hbfs with { Title = "Where Is My Mind? - 2007 Remaster", Artists = [new MusicArtistRef("1", "Pixies")], DurationMs = 229000 };
Check(MusicAudio.Best([new("N3oCS85HvpY", "Where Is My Mind?", "Pixies - Topic", 229), new("49FB9hhoO6c", "Pixies - Where Is My Mind? (Live)", "Pixies", 228)], mind)?.Id == "N3oCS85HvpY",
    "a remastered song matches YouTube's copy that does not name the remaster");
Check(MusicAudio.Best([new("OJ62RzJkYUo", "Where Is My Mind?", "PixiesOfficial", 230), new("Lyrics00001", "Pixies - Where Is My Mind (Lyrics)", "AA MUSIC", 227)], mind with { DurationMs = 234973 })?.Id == "OJ62RzJkYUo",
    "a remaster 5 s longer than the artist's own upload still finds it");
Check(MusicAudio.Best([new("49FB9hhoO6c", "Pixies - Where Is My Mind? (Live)", "Pixies", 228)], mind with { Title = "Where Is My Mind? (Live)" })?.Id == "49FB9hhoO6c"
    && MusicAudio.Best([new("N3oCS85HvpY", "Where Is My Mind?", "Pixies - Topic", 229)], mind with { Title = "Where Is My Mind? (Live)" }) is null,
    "a live recording needs an upload that says live");
var ships = hbfs with { Title = "I Saw Three Ships", Artists = [new MusicArtistRef("1", "Shelley Marsh, Stan's Sister")], DurationMs = 61000 };
Check(MusicAudio.Best([new("Thijstachi0", "I Saw Three Ships | South Park", "Thijstachio", 61), new("ReleaseTop1", "I Saw Three Ships", "Release - Topic", 61)], ships)?.Id == "ReleaseTop1",
    "a song credited to a character plays YouTube's album audio for the release");
Check(MusicAudio.Best([new("ReleaseTop1", "I Saw Three Ships", "Release - Topic", 64)], ships) is null, "album audio not naming the artist must be within 2 s");
Check(MusicAudio.Best([new("ReleaseTop1", "I Saw Three Ships (Remastered)", "Release - Topic", 61)], ships) is null, "album audio not naming the artist must carry the exact title");
Check(MusicAudio.Best([new("CoverTopic1", "Harder Better Faster Stronger", "Some Covers Band - Topic", 225), new("JhulBGMA7G4", "Harder, Better, Faster, Stronger", "Daft Punk - Topic", 225)], hbfs)?.Id == "JhulBGMA7G4",
    "the artist's own Topic upload beats another Topic channel's copy");
Check(MusicAudio.Normalize("Beyoncé & JAY-Z") == "beyonce and jay z" && MusicAudio.Normalize("Simon and Garfunkel") == "simon and garfunkel", "names compare without accents, case or punctuation");
Check(MusicAudio.ParseSearch("[]").Count == 0 && MusicAudio.ParseSearch("""{"entries":{}}""").Count == 0, "odd search answers give no results");
var tagged = Flac("REPLAYGAIN_TRACK_GAIN=-2.5");
Check(MusicGain.AudioStart([.. tagged, 0xFF, 0xF8]) == tagged.Length && MusicGain.AudioStart(tagged[..^1]) is null && MusicGain.AudioStart("ID3x0000"u8) is null,
    "FLAC audio starts after the last metadata block; cut short or not FLAC gives none");
var single = new MusicRelease("155102851176075264", "Single", [new("155102851176075265", "Artist"), new("155102851176075266", "Guest")], "SINGLE", new DateTime(2023, 5, 1), null, null, 1,
    [new MusicTrack("155102871061270528", "Song", [new("155102851176075265", "Artist")], "155102851176075264", null, 1000, null, false, 1, 1)]);
var original = Flac("TITLE=Song (old)", "ARTIST=Artist", "ALBUM=Other Album", "ALBUMARTIST=Someone", "REPLAYGAIN_TRACK_GAIN=-5.6", "REPLAYGAIN_ALBUM_GAIN=-9.1", "REPLAYGAIN_ALBUM_PEAK=1.0",
    "BARCODE=123", "MUSICBRAINZ_ALBUMID=x", "ISRC=GBAYE9701376");
var retagged = MusicTags.Retag([.. original, 0xFF, 0xF8, 1, 2], MusicTags.For(single, single.Tracks[0]))!;
var retaggedText = Encoding.UTF8.GetString(retagged);
Check(MusicGain.AudioStart([.. retagged, 0xFF, 0xF8]) == retagged.Length && retagged.AsSpan(8, 34).SequenceEqual(original.AsSpan(8, 34))
    && MusicGain.Parse(retagged) == new ReplayGain(-5.6, null, null, null), "a saved song keeps its stream info and track gain, and drops another album's gain");
Check(retaggedText.Contains("ALBUM=Single") && retaggedText.Contains("ALBUMARTIST=Artist") && retaggedText.Contains("ALBUMARTIST=Guest")
    && !retaggedText.Contains("Other Album") && !retaggedText.Contains("Someone") && retaggedText.Contains("ARTIST=Artist") && retaggedText.Contains("TRACKNUMBER=1")
    && retaggedText.Contains("DATE=2023-05-01") && !retaggedText.Contains("(old)"), "a saved song is tagged with the release it was saved from");
Check(!retaggedText.Contains("BARCODE") && !retaggedText.Contains("MUSICBRAINZ_ALBUMID") && retaggedText.Contains("ISRC=GBAYE9701376"),
    "another album's own identifiers go, the recording's stay");
static List<int> BlockTypes(byte[] flac)
{
    var types = new List<int>();
    for (var at = 4; at + 4 <= flac.Length; )
    {
        types.Add(flac[at] & 0x7f);
        var last = (flac[at] & 0x80) != 0;
        at += 4 + ((flac[at + 1] << 16) | (flac[at + 2] << 8) | flac[at + 3]);
        if (last) break;
    }
    return types;
}
byte[] withPicture = [.. original[..42], 0x06, 0, 0, 2, 9, 9, .. original[42..]];
Check(MusicTags.Retag(withPicture, MusicTags.For(single, single.Tracks[0])) is { } noPicture && BlockTypes(noPicture).SequenceEqual([0, 4])
    && MusicTags.Retag(withPicture, MusicTags.For(single with { Title = "Other Album" }, single.Tracks[0])) is { } kept && BlockTypes(kept).SequenceEqual([0, 4, 6]),
    "another album's embedded picture goes; the same album's stays");
Check(MusicGain.Parse(MusicTags.Retag(Flac("ALBUM=single", "REPLAYGAIN_ALBUM_GAIN=-3"), MusicTags.For(single, single.Tracks[0]))!)?.AlbumGain == -3,
    "the album gain stays when the song already belonged to that album");
Check(MusicTags.Retag([.. "fLaC"u8, 0, 0, 0, 34, .. new byte[34], .. Enumerable.Range(0, 1200).SelectMany(_ => new byte[] { 1, 0, 0, 0 }), 0x81, 0, 0, 0], []) is null
    && MusicTags.Retag("ID3x0000"u8, []) is null && MusicTags.Retag(original[..^2], []) is null
    && MusicTags.Retag([.. "fLaC"u8, 0x84, 0, 0, 0], []) is null, "retagging refuses what is not a whole FLAC header");
MusicGain.Remember(Flac("REPLAYGAIN_TRACK_GAIN=-2.5"), "155102871061270599", "155102871061270598");
Check(MusicGain.For("155102871061270598")?.TrackGain == -2.5 && MusicGain.For("155102871061270597") is null, "ReplayGain is remembered for the clean and explicit ids");
Check(SafeHttp.Allowed(new Uri("https://lrclib.net/api/get?track_name=x"), false) && !SafeHttp.Allowed(new Uri("https://lrclib.net.evil.example/api/get"), false), "lyrics host is a known site");
Check(SubsonicAuth.Verify("sesame", "26719a1196d2a940705a59634eb18eab", "c19b2d", null) && SubsonicAuth.Verify("sesame", "26719A1196D2A940705A59634EB18EAB", "c19b2d", null)
    && !SubsonicAuth.Verify("sesame", "26719a1196d2a940705a59634eb18eab", "c19b2e", null) && !SubsonicAuth.Verify("sesame", "26719a1196d2a940705a59634eb18eab", "short", null),
    "Subsonic token auth matches the documented vector and needs a real salt");
Check(SubsonicAuth.Verify("sesame", null, null, "sesame") && SubsonicAuth.Verify("sesame", null, null, "enc:736573616d65") && !SubsonicAuth.Verify("sesame", null, null, "enc:zz")
    && !SubsonicAuth.Verify("sesame", null, null, null), "Subsonic plain and hex passwords");
Check(SubsonicController.ParseTrack("tr-155102851176075264-155102871061270528") == ("155102851176075264", "155102871061270528")
    && SubsonicController.ParseTrack("tr-1-2") is null && SubsonicController.ParseTrack("tr-155102851176075264-155102871061270528-x") is null
    && SubsonicController.ParseId("al-155102851176075264", "al") == "155102851176075264" && SubsonicController.ParseId("al-../x", "al") is null
    && SubsonicController.ParseId("ar-155102851176075264", "al") is null && SubsonicController.ParsePlaylist("pl-" + Guid.Empty.ToString("N")) == Guid.Empty
    && SubsonicController.ParsePlaylist("pl-x") is null, "Subsonic IDs");
Check(SubsonicController.ParseRange("bytes=0-1", 1000) == (0, 1) && SubsonicController.ParseRange("bytes=500-", 1000) == (500, 999)
    && SubsonicController.ParseRange("bytes=900-5000", 1000) == (900, 999) && SubsonicController.ParseRange("bytes=-100", 1000) == (900, 999)
    && SubsonicController.ParseRange("bytes=0-1,5-9", 1000) is null && SubsonicController.ParseRange("items=0-1", 1000) is null
    && SubsonicController.ParseRange("bytes=1000-", 1000) is (1000, 999), "converted MP3 ranges: open, clamped, suffix; lists and other units refused, past the end detectable");
Check(SubsonicController.Choose(null, null) == (SubsonicController.AudioFormat.Raw, 0) && SubsonicController.Choose("raw", "128") == (SubsonicController.AudioFormat.Raw, 0)
    && SubsonicController.Choose(null, "128") == (SubsonicController.AudioFormat.Mp3, 128)
    && SubsonicController.Choose("opus", null) == (SubsonicController.AudioFormat.Opus, 160) && SubsonicController.Choose("mp3", "9999") == (SubsonicController.AudioFormat.Mp3, 320)
    && SubsonicController.Choose("flac", "0") == (SubsonicController.AudioFormat.Raw, 0), "Subsonic keeps FLAC unless a lossy format or a low bit rate is asked for");
Check(SubsonicController.Choose("mp3", null, true) == (SubsonicController.AudioFormat.Raw, 0) && SubsonicController.Choose("opus", "1411", true) == (SubsonicController.AudioFormat.Raw, 0)
    && SubsonicController.Choose("mp3", "320", true) == (SubsonicController.AudioFormat.Mp3, 320) && SubsonicController.Choose(null, "128", true) == (SubsonicController.AudioFormat.Mp3, 128),
    "preferring lossless, MP3 without a real bit rate limit gets FLAC; a data saving limit still converts");
var subsonicNode = SubsonicResponse.Root(true).One(new SubsonicNode("album").Set("id", "al-1").Set("songCount", 2).Set("year", null)
    .Add(new SubsonicNode("song").Set("title", "A <\"b\"> & c\u0001").Set("isrc", new[] { "GBDUW0000053" })).Add(new SubsonicNode("song").Set("title", "B")));
var subsonicJson = JsonDocument.Parse(SubsonicResponse.Json(subsonicNode)).RootElement.GetProperty("subsonic-response");
Check(subsonicJson.GetProperty("status").GetString() == "ok" && subsonicJson.GetProperty("openSubsonic").GetBoolean()
    && subsonicJson.GetProperty("album").GetProperty("songCount").GetInt32() == 2 && !subsonicJson.GetProperty("album").TryGetProperty("year", out _)
    && subsonicJson.GetProperty("album").GetProperty("song").GetArrayLength() == 2
    && subsonicJson.GetProperty("album").GetProperty("song")[0].GetProperty("isrc")[0].GetString() == "GBDUW0000053", "Subsonic JSON: fields, arrays for repeated elements, nulls left out");
var subsonicXml = System.Xml.Linq.XDocument.Parse(System.Text.Encoding.UTF8.GetString(SubsonicResponse.Xml(subsonicNode)));
var subsonicNs = System.Xml.Linq.XNamespace.Get("http://subsonic.org/restapi");
Check(subsonicXml.Root!.Name == subsonicNs + "subsonic-response" && subsonicXml.Root.Element(subsonicNs + "album")!.Elements(subsonicNs + "song").Count() == 2
    && subsonicXml.Root.Element(subsonicNs + "album")!.Element(subsonicNs + "song")!.Attribute("title")!.Value == "A <\"b\"> & c",
    "Subsonic XML: attributes escaped, control characters dropped");
var throttledCalls = 0;
HttpResponseMessage Throttled(int ok) => ++throttledCalls >= ok ? new HttpResponseMessage(HttpStatusCode.PartialContent)
    : new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMilliseconds(5)) } };
Check((await SafeHttp.PatientAsync(() => Task.FromResult(Throttled(3)), default)).StatusCode == HttpStatusCode.PartialContent && throttledCalls == 3,
    "a throttled media request is retried until the catalog answers");
throttledCalls = 0;
Check((await SafeHttp.PatientAsync(() => Task.FromResult(Throttled(9)), default)).StatusCode == HttpStatusCode.TooManyRequests && throttledCalls == 3
    && (await SafeHttp.PatientAsync(() => Task.FromResult(Throttled(99)), default, attempts: 1)).StatusCode == HttpStatusCode.TooManyRequests && throttledCalls == 4,
    "throttle retries are bounded, and video gets none");
var musicStoreRoot = Path.Combine(Path.GetTempPath(), "streamfin-music-" + Guid.NewGuid().ToString("N"));
try
{
    var listener = Guid.NewGuid();
    var musicStore = new MusicLibraryStore(musicStoreRoot);
    var played = musicSearch.Tracks[0];
    for (var i = 0; i < MusicLibraryStore.PlayLimit + 20; i++) await musicStore.RecordPlayAsync(listener, played with { Id = (155102871061270528L + i % 3).ToString(System.Globalization.CultureInfo.InvariantCulture) }, "Discovery", default);
    var reloaded = await new MusicLibraryStore(musicStoreRoot).ReadAsync(listener, default);
    Check(reloaded.Plays.Count == MusicLibraryStore.PlayLimit && MusicLibraryStore.Recent(reloaded, 10).Count == 3 && musicStore.Version(listener) > 0, "music history persists, is capped and lists each track once");
    File.WriteAllText(Path.Combine(musicStoreRoot, listener.ToString("N") + ".json"), "{not json");
    Check((await new MusicLibraryStore(musicStoreRoot).ReadAsync(listener, default)).Plays.Count == 0, "damaged music history does not break music");
    Check((await musicStore.ReadAsync(Guid.NewGuid(), default)).Plays.Count == 0, "music history is per user");
    var saver = Guid.NewGuid();
    await musicStore.UpdateAsync(saver, l =>
    {
        l.Saves.Add(new MusicSave("155102851176075264", new string('x', 500), "Artist", MusicSaver.Queued, 0, 10, null, DateTime.UtcNow));
        l.Saves.Add(new MusicSave("155102851176075264", "Duplicate", "Artist", MusicSaver.Saved, 10, 10, null, DateTime.UtcNow));
    }, default);
    var saves = (await new MusicLibraryStore(musicStoreRoot).ReadAsync(saver, default)).Saves;
    Check(saves.Count == 1 && saves[0].State == MusicSaver.Queued && saves[0].Title.Length == 200, "the save queue persists once per album with bounded text");
    File.WriteAllText(Path.Combine(musicStoreRoot, saver.ToString("N") + ".json"),
        """{"Saves":[{"ReleaseId":"../../etc","Title":"x","Artist":"y","State":"queued","Queued":"2026-10-27T00:00:00Z"},{"ReleaseId":"155102851176075264","Title":"x","Artist":"y","State":"run","Queued":"2026-10-27T00:00:00Z"},{"ReleaseId":"155102851176075264","Title":"x","Artist":"y","State":"saved","Queued":"2026-10-27T00:00:00Z"}]}""");
    Check((await new MusicLibraryStore(musicStoreRoot).ReadAsync(saver, default)).Saves.Single().State == MusicSaver.Saved, "a stored save with a bad release ID or state is dropped");
}
finally { if (Directory.Exists(musicStoreRoot)) Directory.Delete(musicStoreRoot, true); }

var clock = new DateTime(2026, 10, 30, 12, 0, 0, DateTimeKind.Utc);
var breaker = new CatalogBreaker(3, TimeSpan.FromSeconds(30));
breaker.Failure(clock);
breaker.Failure(clock.AddSeconds(1));
Check(breaker.Usable(clock.AddSeconds(1)) && breaker.Allow(clock.AddSeconds(1)), "two catalog failures do not count it as down");
Check(breaker.Failure(clock.AddSeconds(2)) && !breaker.Usable(clock.AddSeconds(3)) && !breaker.Allow(clock.AddSeconds(3)), "the third failure in a row counts the catalog as down");
Check(breaker.Status(clock.AddSeconds(3)) is { State: SourceHealth.Down, LastError: "no answer" } downStatus && downStatus.NextCheck == clock.AddSeconds(32), "the first pause is 30 s");
Check(breaker.Allow(clock.AddSeconds(32)) && !breaker.Allow(clock.AddSeconds(33)), "while down, one request per pause checks whether it is back");
Check(!breaker.Failure(clock.AddSeconds(34)) && breaker.Status(clock.AddSeconds(34)).NextCheck == clock.AddSeconds(94), "a failed check keeps it down and doubles the pause");
Check(breaker.Success(clock.AddSeconds(95)) && breaker.Status(clock.AddSeconds(95)).State == SourceHealth.Recovering && breaker.Usable(clock.AddSeconds(95)),
    "an answer starts recovery, and an unprobed source lets requests through meanwhile");
Check(!breaker.Success(clock.AddSeconds(96)) && breaker.Success(clock.AddSeconds(97)) && breaker.Status(clock.AddSeconds(97)).State == SourceHealth.Healthy,
    "three answers in a row make it healthy again");
var spread = new CatalogBreaker(3, TimeSpan.FromSeconds(30));
spread.Failure(clock);
spread.Failure(clock.AddSeconds(10));
spread.Failure(clock.AddSeconds(45));
Check(spread.Usable(clock.AddSeconds(46)), "failures spread over minutes do not count the catalog as down");
var sluggish = new CatalogBreaker();
for (var i = 0; i < 3; i++) sluggish.Success(clock.AddSeconds(i), TimeSpan.FromSeconds(20));
Check(sluggish.Status(clock.AddSeconds(3)) is { State: SourceHealth.Down, LastError: "answered after 20 s" }, "answers slower than 8 s count as failures");
var heads = new CatalogBreaker();
for (var i = 0; i < 3; i++) heads.Success(clock.AddSeconds(i), TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(5));
var calls = new CatalogBreaker();
for (var i = 0; i < 3; i++) calls.Success(clock.AddSeconds(i), TimeSpan.FromSeconds(6));
Check(!heads.Usable(clock.AddSeconds(3)) && calls.Usable(clock.AddSeconds(3)), "an audio head is held to 5 s, a catalog call to 8 s");
var probed = new CatalogBreaker(probed: true);
for (var i = 0; i < 3; i++) probed.Failure(clock.AddSeconds(i));
var pauses = new List<int>();
var at = clock.AddSeconds(2);
for (var i = 0; i < 7; i++)
{
    var next = probed.Status(at).NextCheck!.Value;
    pauses.Add((int)(next - at).TotalSeconds);
    at = next;
    if (i < 6) probed.Checked(at, "HTTP 522");
}
Check(pauses.SequenceEqual(new[] { 30, 60, 120, 300, 600, 900, 900 }), "the pause between checks grows from 30 s to 15 min");
Check(!probed.Allow(at.AddHours(1)) && !probed.Due(at.AddHours(1)), "user requests never check a probed source");
Check(!probed.Success(at) && !probed.Failure(at) && probed.Status(at).State == SourceHealth.Down, "only the prober's checks move a probed source that is down");
Check(probed.Checked(at, null) && !probed.Usable(at) && !probed.Allow(at) && probed.Status(at).NextCheck == at.AddSeconds(20),
    "a good check starts recovery, and users still wait for two more 20 s apart");
Check(!probed.Checked(at.AddSeconds(20), null) && probed.Checked(at.AddSeconds(40), "HTTP 522") && probed.Status(at.AddSeconds(40)).NextCheck == at.AddSeconds(40 + 900),
    "a failure while recovering goes back down at the next pause");
probed.Checked(at.AddSeconds(940), null);
probed.Checked(at.AddSeconds(960), null);
Check(probed.Checked(at.AddSeconds(980), null) && probed.Usable(at.AddSeconds(980)) && probed.Allow(at.AddSeconds(980)), "three good checks make a probed source healthy");
var back = at.AddSeconds(980);
for (var i = 0; i < 3; i++) probed.Failure(back.AddMinutes(5).AddSeconds(i));
Check(probed.Status(back.AddMinutes(6)).NextCheck == back.AddMinutes(5).AddSeconds(2 + 900), "going down again soon after keeps the long pause");
var settled = new CatalogBreaker(probed: true);
for (var i = 0; i < 3; i++) settled.Failure(clock.AddSeconds(i));
settled.Checked(clock.AddSeconds(32), "HTTP 522");
foreach (var second in new[] { 92, 112, 132 }) settled.Checked(clock.AddSeconds(second), null);
for (var i = 0; i < 3; i++) settled.Failure(clock.AddSeconds(132).AddMinutes(31).AddSeconds(i));
Check(settled.Status(clock.AddHours(1)).NextCheck == clock.AddSeconds(132 + 2 + 30).AddMinutes(31), "after 30 healthy minutes an outage starts over at 30 s");
Check(MusicAudio.UseCatalog(null, true, true, false, true) && !MusicAudio.UseCatalog(null, true, false, false, true) && MusicAudio.UseCatalog(null, false, false, false, true)
    && MusicAudio.UseCatalog("monochrome", false, false, false, true) && !MusicAudio.UseCatalog("youtube", true, true, false, true),
    "with YouTube ready, a Monochrome that is not healthy is skipped at once");
Check(!MusicAudio.UseCatalog(null, true, true, false, false) && !MusicAudio.UseCatalog(null, false, true, false, false) && !MusicAudio.UseCatalog("monochrome", false, true, false, false),
    "Monochrome switched off is never asked for a song");
Check(!MusicAudio.UseCatalog(null, true, true, false, true, locked: true) && !MusicAudio.UseCatalog(null, false, true, false, true, locked: true)
    && !MusicAudio.UseCatalog("monochrome", false, true, false, true, locked: true), "Monochrome locked behind its playback check is not asked for a song, with or without YouTube");
var lockedHealth = new MonochromeHealth(probed: false);
lockedHealth.Answered(HttpStatusCode.PartialContent);
Check(lockedHealth.AudioConfirmed && !lockedHealth.AudioLocked && lockedHealth.AudioUsable, "a song that starts from Monochrome confirms its audio");
lockedHealth.Answered(HttpStatusCode.Unauthorized);
Check(lockedHealth.AudioLocked && !lockedHealth.AudioConfirmed && !lockedHealth.AudioUsable && lockedHealth.Usable && lockedHealth.LockedUntil > DateTime.UtcNow.AddMinutes(59),
    "a 401 for a song locks Monochrome's songs for an hour, while its catalog stays usable");
lockedHealth.Answered(HttpStatusCode.NotFound);
Check(lockedHealth.AudioLocked, "a missing song says nothing about the lock");
lockedHealth.Answered(HttpStatusCode.OK);
Check(!lockedHealth.AudioLocked && lockedHealth.AudioUsable, "a song that starts again lifts the lock");
lockedHealth.Answered(HttpStatusCode.Forbidden);
Check(lockedHealth.AudioLocked, "a 403 for a song locks too");
Check(MusicAudio.Unplayable("Monochrome is switched off", null) == "This song cannot be played right now: Monochrome is switched off. Turning on YouTube under Music in the StreamFin settings lets songs play anyway."
    && MusicAudio.Unplayable("the music catalog is not answering", "YouTube has no video that matches its title, artist and length")
        == "This song cannot be played right now: the music catalog is not answering, and YouTube has no video that matches its title, artist and length.",
    "a song that cannot play says why for each source, and how to turn on YouTube when it is off");
Check(Plugin.Ordered(["youtube", "nope", "youtube"], "monochrome", "youtube").SequenceEqual(new[] { "youtube", "monochrome" })
    && Plugin.Ordered(null, "monochrome", "youtube").SequenceEqual(new[] { "monochrome", "youtube" }) && Plugin.Ordered(["tidal"], "monochrome").SequenceEqual(new[] { "monochrome" }),
    "a saved source order drops unknown names and duplicates, and missing sources go last");
Check(new Configuration().MusicPlayOrder.SequenceEqual(new[] { "monochrome", "youtube" }) && new Configuration().MusicSearchOrder[0] == "monochrome", "Monochrome is first by default");
Check(MusicAudio.Order(null).SequenceEqual(new[] { "monochrome", "arcod", "youtube" }) && MusicAudio.Order(["monochrome", "youtube"]).SequenceEqual(new[] { "monochrome", "arcod", "youtube" })
    && MusicAudio.Order(["youtube", "monochrome"]).SequenceEqual(new[] { "arcod", "youtube", "monochrome" })
    && MusicAudio.Order(["youtube", "arcod", "monochrome"]).SequenceEqual(new[] { "youtube", "arcod", "monochrome" }),
    "an order saved before ARCOD puts it just ahead of YouTube, and a saved place for it is kept");
Check(!new Configuration().MusicArcod, "ARCOD is off by default");
Check(MusicAudio.Unplayable("Monochrome is locked", "YouTube did not answer in time", "ARCOD does not have it")
        == "This song cannot be played right now: Monochrome is locked, ARCOD does not have it, and YouTube did not answer in time."
    && MusicAudio.Unplayable("Monochrome is locked", null, "ARCOD does not have it")
        == "This song cannot be played right now: Monochrome is locked, and ARCOD does not have it. Turning on YouTube under Music in the StreamFin settings lets songs play anyway.",
    "a song that cannot play says why for ARCOD too");
const string arcodSearch = """
    {"success":true,"data":{"tracks":{"total":5,"items":[
      {"id":5120486,"title":"One More Time","version":"Radio Edit","performer":{"name":"Daft Punk"},"isrc":"GBDUW0000050","duration":320,"streamable":true},
      {"id":1068442,"title":"One More Time","version":null,"performer":{"name":"Daft Punk"},"isrc":"GBDUW0000053","duration":320,"streamable":true,"audio_info":{"replaygain_track_gain":-5.65,"replaygain_track_peak":0.979767}},
      {"id":9,"title":"One More Time","version":"Live","performer":{"name":"Daft Punk"},"isrc":"GBDUW0000099","duration":321,"streamable":true,"audio_info":{"replaygain_track_gain":900,"replaygain_track_peak":-1}},
      {"id":7,"title":"One More Time","performer":{"name":"Daft Punk"},"isrc":"gbduw0000053","duration":340,"streamable":true},
      {"id":8,"title":"One More Time","performer":{"name":"Daft Punk"},"isrc":"GBDUW0000053","duration":321,"streamable":false},
      {"id":"x","title":"Bad id","duration":1},{"id":3,"title":"No length"},"junk"]}}}
    """;
var arcodHits = Arcod.ParseSearch(arcodSearch);
Check(arcodHits.Count == 5 && arcodHits[0] is { Id: 5120486, Version: "Radio Edit", Artist: "Daft Punk" } && arcodHits[3].Isrc == "GBDUW0000053" && !arcodHits[4].Streamable,
    "ARCOD's search is read with each song's id, version, artist, ISRC and length, and malformed entries are skipped");
Check(arcodHits[1].Gain == new ReplayGain(-5.65, null, 0.979767, null) && arcodHits[2].Gain is null && arcodHits[0].Gain is null,
    "ARCOD's ReplayGain is read from its search, and out of range values are dropped");
Reject(() => Arcod.ParseSearch("""{"success":false,"error":"nope"}"""), "an ARCOD search in another format is refused");
Guid[] streamFinChannels = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
var otherChannel = Guid.NewGuid();
Check(ChannelGrants.With(new MediaBrowser.Model.Users.UserPolicy { EnableAllChannels = false, EnabledChannels = [otherChannel] }, streamFinChannels) is { Length: 4 } granted
    && granted.Contains(otherChannel) && streamFinChannels.All(granted.Contains)
    && ChannelGrants.With(new MediaBrowser.Model.Users.UserPolicy { EnableAllChannels = true, EnabledChannels = [] }, streamFinChannels) is null
    && ChannelGrants.With(new MediaBrowser.Model.Users.UserPolicy { EnableAllChannels = false, EnabledChannels = [.. streamFinChannels, otherChannel] }, streamFinChannels) is null,
    "an allowed user Jellyfin hides channels from gets StreamFin's channels added, keeping the others, and nothing changes when they already see them");
var oneMoreTime = new MusicTrack("1", "One More Time", [new MusicArtistRef("a", "Daft Punk")], "r", null, 320_000, "GBDUW0000053", false, null, null);
Check(Arcod.Pick(arcodHits, oneMoreTime)?.Id == 1068442, "ARCOD's song is the one with the same ISRC and the closest length, never one it cannot stream");
Check(Arcod.Pick(arcodHits, oneMoreTime with { Isrc = "USIR10211559" }) is null, "a song ARCOD does not list under its ISRC is not matched by name");
Check(Arcod.Pick(arcodHits, oneMoreTime with { DurationMs = 345_000 })?.Id == 7 && Arcod.Pick(arcodHits, oneMoreTime with { DurationMs = 400_000 }) is null,
    "the same ISRC is taken up to 10 s apart");
Check(Arcod.Pick(arcodHits, oneMoreTime with { Isrc = null })?.Id is 5120486 or 1068442 && Arcod.Pick(arcodHits, oneMoreTime with { Isrc = null, Title = "One More Time (Live)" })?.Id == 9
    && Arcod.Pick(arcodHits, oneMoreTime with { Isrc = null, Artists = [new MusicArtistRef("b", "Someone Else")] }) is null
    && Arcod.Pick(arcodHits, oneMoreTime with { Isrc = null, DurationMs = 316_000 }) is null,
    "without an ISRC, ARCOD's song needs the same title, version and artist within 3 s");
var arcodLink = "https://api.arcod.xyz/v2/stream/play?t=v1.pS8qk7yar5mlO3P1lt4LljWPRyRxR4v8a_mMXA";
Check(Arcod.ParseTicket($$"""{"url":"{{arcodLink}}","mimeType":"audio/flac","quality":6,"trackId":"1068442"}""", 1068442) == new Uri(arcodLink)
    && Arcod.ParseTicket($$"""{"url":"{{arcodLink}}","mimeType":"audio/flac","trackId":1068442}""", 1068442) is not null,
    "ARCOD's FLAC link for the song asked for is taken");
foreach (var (json, why) in new[] {
    ($$"""{"url":"{{arcodLink}}","mimeType":"audio/mpeg","trackId":"1068442"}""", "not FLAC"),
    ($$"""{"url":"{{arcodLink}}","mimeType":"audio/flac","trackId":"5"}""", "another song"),
    ("""{"url":"https://evil.example/v2/stream/play?t=v1.pS8qk7yar5mlO3P1lt4Llj","mimeType":"audio/flac","trackId":"1068442"}""", "another host"),
    ("""{"url":"http://api.arcod.xyz/v2/stream/play?t=v1.pS8qk7yar5mlO3P1lt4Llj","mimeType":"audio/flac","trackId":"1068442"}""", "plain http"),
    ("""{"url":"https://api.arcod.xyz:8443/v2/stream/play?t=v1.pS8qk7yar5mlO3P1lt4Llj","mimeType":"audio/flac","trackId":"1068442"}""", "another port"),
    ("""{"url":"https://user@api.arcod.xyz/v2/stream/play?t=v1.pS8qk7yar5mlO3P1lt4Llj","mimeType":"audio/flac","trackId":"1068442"}""", "user info"),
    ("""{"url":"https://api.arcod.xyz/v2/download?t=v1.pS8qk7yar5mlO3P1lt4Llj","mimeType":"audio/flac","trackId":"1068442"}""", "another path"),
    ("""{"url":"https://api.arcod.xyz/v2/stream/play?t=v1.pS8qk7yar5mlO3P1lt4Llj&next=https://evil.example","mimeType":"audio/flac","trackId":"1068442"}""", "an extra parameter"),
    ("""{"error":"TRACK_UNAVAILABLE"}""", "an error") })
    Check(Arcod.ParseTicket(json, 1068442) is null, "ARCOD's link is refused with " + why);
Check(SafeHttp.Allowed(new Uri(arcodLink), true) && SafeHttp.Allowed(Arcod.SearchUri("GBDUW0000053"), false) && !SafeHttp.Allowed(new Uri("https://evil.arcod.xyz/x"), true),
    "ARCOD's site and stream host are allowed, nothing else under its name");
Check(Arcod.SearchUri("Daft Punk One & Two?").Query == "?q=Daft%20Punk%20One%20%26%20Two%3F&offset=0" && Arcod.TicketUri(1068442).PathAndQuery == "/api/player/stream/1068442?quality=6",
    "ARCOD's addresses escape the search and ask for CD quality");
Check(MusicAudio.SameVersion("One More Time (Radio Edit)", "One More Time") && !MusicAudio.SameVersion("One More Time (Live)", "One More Time"),
    "an edit is the same version, a live one is not");
var albumOrder = new[] { "1", "2", "3" }.Select(n => new MusicTrack("15510285117607526" + n, n, [], "155102851176075264", null, 1000, null, false, 1, int.Parse(n))).ToArray();
Check(MusicPrefetch.Next(albumOrder, albumOrder[0].Id)?.Title == "2" && MusicPrefetch.Next(albumOrder, albumOrder[2].Id) is null && MusicPrefetch.Next(albumOrder, "x") is null,
    "the song after one is the next in its list, and the last song has none");
Check(MusicPrefetch.Next([albumOrder[0], albumOrder[1], albumOrder[0], albumOrder[2]], albumOrder[0].Id) is null, "a song listed twice has no guessed next song");
Check(new Configuration().MusicPrefetch, "the next song is got ready by default");
Check(new Configuration().MusicMonochrome && new Configuration().MusicDeezer && !new Configuration().MusicYouTube, "Monochrome and Deezer are on by default, YouTube off");
var starting = new CatalogBreaker(probed: true);
Check(starting.Checked(clock, "no answer in time") && starting.Status(clock) is { State: SourceHealth.Down } startup && startup.NextCheck == clock.AddSeconds(30),
    "one failed check at startup counts Monochrome as down at once");
Check(await MonochromeProbe.CheckAsync(_ => Task.CompletedTask, _ => Task.FromResult(HttpStatusCode.PartialContent), default) is null
    && await MonochromeProbe.CheckAsync(_ => throw new SourceStatusException(522), null, default) == "HTTP 522"
    && await MonochromeProbe.CheckAsync(_ => Task.CompletedTask, _ => Task.FromResult((HttpStatusCode)502), default) == "audio HTTP 502"
    && await MonochromeProbe.CheckAsync(_ => Task.CompletedTask, _ => Task.FromResult(HttpStatusCode.NotFound), default) == "gone"
    && await MonochromeProbe.CheckAsync(_ => throw new RateLimitedException("x", null), null, default) is null, "a check reports what went wrong, and a 429 is not an outage");
Check(CatalogBreaker.IsOutage(new SourceStatusException(522), default) && CatalogBreaker.IsOutage(new HttpRequestException(), default)
    && CatalogBreaker.IsOutage(new TaskCanceledException(), default) && !CatalogBreaker.IsOutage(new SourceStatusException(404), default)
    && !CatalogBreaker.IsOutage(new RateLimitedException("x", null), default), "timeouts, lost connections and 5xx are outages; 404 and 429 are not");
using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    Check(!CatalogBreaker.IsOutage(new TaskCanceledException(), cancelled.Token), "a caller giving up is not an outage");
}
var outageCalls = 0;
HttpResponseMessage Flaky(int ok) => ++outageCalls >= ok ? new HttpResponseMessage(HttpStatusCode.PartialContent) : new HttpResponseMessage((HttpStatusCode)522);
Check((await SafeHttp.PatientAsync(() => Task.FromResult(Flaky(2)), default, outages: true)).StatusCode == HttpStatusCode.PartialContent && outageCalls == 2,
    "a media request the catalog answers with 522 is tried again");
outageCalls = 0;
Check((await SafeHttp.PatientAsync(() => Task.FromResult(Flaky(2)), default)).StatusCode == (HttpStatusCode)522 && outageCalls == 1, "without outages, a 5xx is not retried");
outageCalls = 0;
Check((await SafeHttp.PatientAsync(() => ++outageCalls < 2 ? throw new HttpRequestException("reset") : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)), default,
    outages: true)).StatusCode == HttpStatusCode.OK && outageCalls == 2, "a dropped connection to the catalog is tried again");

var metaRoot = Path.Combine(Path.GetTempPath(), "streamfin-meta-" + Guid.NewGuid().ToString("N"));
try
{
    var meta = new MusicMetadataStore(Microsoft.Extensions.Logging.Abstractions.NullLogger<MusicMetadataStore>.Instance, metaRoot);
    const string storedRelease = """{"releaseId":"155102851176075264","title":"Stored","tracks":[{"trackId":"155102871061270528","title":"Kept","duration":200000}]}""";
    await meta.WriteAsync("release", "155102851176075264", storedRelease);
    Check(meta.Has("release", "155102851176075264") && meta.Read("release", "155102851176075264") == storedRelease, "catalog answers are kept on disk");
    await meta.WriteAsync("release", "../../etc/passwd", "x");
    await meta.WriteAsync("settings", "155102851176075264", "x");
    Check(meta.Read("release", "../../etc/passwd") is null && !meta.Has("settings", "155102851176075264")
        && Directory.EnumerateFiles(metaRoot, "*", SearchOption.AllDirectories).Count() == 1, "stored metadata is named by kind and validated id only");
    using (var offline = new MusicCatalog(new SafeHttp(), meta))
    {
        var stored = await offline.ReleaseAsync("155102851176075264", default);
        Check(stored.Title == "Stored" && stored.Tracks.Single().Title == "Kept" && offline.HasRelease("155102851176075264"),
            "a stored album answers at once, without waiting for the catalog");
        Check(offline.KnownTrack("155102871061270528")?.Title == "Kept", "songs in a stored album are known by id, for queues");
    }
    const string deezerStored = """{"album":{"id":302127,"title":"From Deezer"},"tracks":{"data":[{"id":3135553,"title":"One More Time","duration":320}]}}""";
    await meta.WriteAsync("release", "dz302127", deezerStored);
    Check(File.Exists(Path.Combine(metaRoot, Deezer.Host, "release", "dz302127.json")), "Deezer answers are kept apart from the catalog's");
    using (var offline = new MusicCatalog(new SafeHttp(), meta))
        Check((await offline.ReleaseAsync("dz302127", default)).Tracks.Single().Id == "dz3135553" && offline.HasRelease("dz302127"), "a stored Deezer album answers through Deezer's parser");
    Directory.CreateDirectory(Path.Combine(metaRoot, MusicCatalog.ApiHost, "release"));
    File.WriteAllText(Path.Combine(metaRoot, MusicCatalog.ApiHost, "release", "155102851176075265.json"), "{not json");
    using (var damaged = new MusicCatalog(new SafeHttp(), meta))
    {
        try { await damaged.ReleaseAsync("155102851176075265", new CancellationTokenSource(TimeSpan.FromMilliseconds(1)).Token); }
        catch (Exception ex) when (ex is ProviderException or OperationCanceledException) { }
        Check(!meta.Has("release", "155102851176075265"), "a damaged stored album is read as missing and removed, not a crash");
    }
}
finally { if (Directory.Exists(metaRoot)) Directory.Delete(metaRoot, true); }

var streamInfo = new byte[42];
"fLaC"u8.CopyTo(streamInfo);
streamInfo[4] = 0x80;
streamInfo[7] = 34;
// 96 kHz, 2 channels, 24 bits: rate 0x17700 over 20 bits, then (channels - 1) and (bits - 1).
streamInfo[18] = 0x17; streamInfo[19] = 0x70; streamInfo[20] = 0x0 << 4 | 1 << 1 | 1; streamInfo[21] = 0x7 << 4;
Check(MusicGain.Format(streamInfo) == new FlacFormat(96000, 24, 2), "the FLAC header gives sample rate, bit depth and channels");
Check(MusicGain.Format(streamInfo.AsSpan(0, 30)) is null && MusicGain.Format("OggS"u8.ToArray().Concat(new byte[40]).ToArray()) is null, "a short or non-FLAC header gives no format");
MusicGain.Remember(streamInfo, "155102871061270599");
Check(MusicGain.FormatFor("155102871061270599")?.SampleRate == 96000, "the format is kept per song even without ReplayGain tags");
foreach (var key in new[] { "tr-155102851176075264-155102871061270528", "al-155102851176075264", "ar-155102851176075264", "tr-dz302127-dz3135553", "al-dz302127", "ar-dz27" })
    Check(MusicLibraryStore.IsRatingKey(key), "rating key " + key);
foreach (var key in new[] { "tr-1-2", "al-../x", "pl-0123", "ar-155102851176075264\n", "", "x-155102851176075264", "tr-dz1", "al-dz1-dz2", "ar-dz0", "tr-dz1-dz2-dz3" })
    Check(!MusicLibraryStore.IsRatingKey(key), "invalid rating key refused " + key.Replace("\n", "\\n"));

var polishRoot = Path.Combine(Path.GetTempPath(), "streamfin-polish-" + Guid.NewGuid().ToString("N"));
try
{
    var keeper = new MusicLibraryStore(polishRoot);
    var listener = Guid.NewGuid();
    var queued = new MusicTrack("155102871061270528", "Kept", [new("155102851176075265", "Artist")], "155102851176075264", null, 200000, null, false, 1, 1);
    await keeper.UpdateAsync(listener, l =>
    {
        l.Ratings["al-155102851176075264"] = 4;
        l.Ratings["../../etc"] = 5;
        l.Ratings["ar-155102851176075265"] = 9;
        l.Queue = new MusicQueue(Enumerable.Repeat(new MusicPlay(queued, "Album", DateTime.UtcNow), MusicLibraryStore.QueueLimit + 5).ToArray(),
            "tr-155102851176075264-155102871061270528", -5, DateTime.UtcNow, new string('c', 500));
        l.Bookmarks.Add(new MusicBookmark(new MusicPlay(queued, "Album", DateTime.UtcNow), 1000, new string('x', 500), DateTime.UtcNow, DateTime.UtcNow));
    }, default);
    var polished = await new MusicLibraryStore(polishRoot).ReadAsync(listener, default);
    Check(polished.Ratings.Count == 1 && polished.Ratings["al-155102851176075264"] == 4, "ratings persist; bad keys and values are dropped");
    Check(polished.Queue is { Entries.Count: MusicLibraryStore.QueueLimit, Position: 0, ChangedBy.Length: 200 } && polished.Changed > DateTime.UtcNow.AddMinutes(-1),
        "the play queue persists, bounded, with the time the library changed");
    Check(polished.Bookmarks.Single().Comment.Length == 200, "bookmarks persist with bounded text");
    Check((await keeper.ReadAsync(Guid.NewGuid(), default)).Queue is null, "a play queue belongs to one user");
    File.WriteAllText(Path.Combine(polishRoot, listener.ToString("N") + ".json"),
        """{"Ratings":{"tr-1-2":3},"Queue":{"Entries":[{"Track":{"Id":"../x","Title":"x","Artists":[],"ReleaseId":"1"},"Album":"a","At":"2026-10-30T00:00:00Z"}],"Current":"<script>","Position":5,"Changed":"2026-10-30T00:00:00Z","ChangedBy":"x"}}""");
    var tampered = await new MusicLibraryStore(polishRoot).ReadAsync(listener, default);
    Check(tampered.Ratings.Count == 0 && tampered.Queue is { Entries.Count: 0, Current: null }, "a tampered library file loses its bad ratings and queue entries");
}
finally { if (Directory.Exists(polishRoot)) Directory.Delete(polishRoot, true); }

Check(MusicArtCache.Type([0xFF, 0xD8, 0xFF, 0xE0]) == "image/jpeg" && MusicArtCache.Type([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0]) == "image/png"
    && MusicArtCache.Type("RIFF0000WEBPVP8 "u8) == "image/webp" && MusicArtCache.Type("<svg onload=x>"u8) is null && MusicArtCache.Type("<html>"u8) is null,
    "cover art is recognised by its first bytes; SVG and HTML are refused");
var artRoot = Path.Combine(Path.GetTempPath(), "streamfin-art-" + Guid.NewGuid().ToString("N"));
try
{
    var art = new MusicArtCache(new SafeHttp(), Microsoft.Extensions.Logging.Abstractions.NullLogger<MusicArtCache>.Instance, artRoot);
    Check(await art.GetAsync("https://apiv2.monochrome.st/default/proxy/x/1.jpg", down: true, default) is null && !Directory.Exists(artRoot),
        "while the catalog is down, a cover not kept is not fetched");
}
finally { if (Directory.Exists(artRoot)) Directory.Delete(artRoot, true); }

Check(MusicRadio.NameKey("AC/DC") == MusicRadio.NameKey("acdc") && MusicRadio.NameKey("Simon & Garfunkel") == MusicRadio.NameKey("simon and garfunkel")
    && MusicRadio.NameKey("Beyoncé") != MusicRadio.NameKey("Beyonce"), "artist names compare without punctuation or case");
const string Mbid = "a74b1b7f-71a5-4011-9441-d0b5e4122711";
string WithMbid(string json) => json.Replace("MBID", Mbid, StringComparison.Ordinal);
Check(MusicRadio.ParseIsrc(WithMbid("""{"recordings":[{"artist-credit":[{"artist":{"id":"MBID","name":"Radiohead"}},{"artist":{"id":"0383dadf-2a4e-4d10-a46a-e9e041da8eb3","name":"Queen"}}]},{"artist-credit":[{"artist":{"id":"MBID","name":"Radiohead"}}]}]}"""), "radiohead") == Mbid,
    "MusicBrainz ISRC lookup picks the credited artist with the catalog's name");
Check(MusicRadio.ParseIsrc("""{"recordings":[{"artist-credit":[{"artist":{"id":"../../x","name":"Radiohead"}}]}]}""", "Radiohead") is null
    && MusicRadio.ParseIsrc("{}", "Radiohead") is null && MusicRadio.ParseIsrc("[]", "Radiohead") is null, "MusicBrainz IDs must be UUIDs");
Check(MusicRadio.ParseArtistSearch(WithMbid("""{"artists":[{"id":"0383dadf-2a4e-4d10-a46a-e9e041da8eb3","score":100,"name":"Radiohead Tribute"},{"id":"MBID","score":80,"name":"Radiohead"}]}"""), "Radiohead") is null
    && MusicRadio.ParseArtistSearch(WithMbid("""{"artists":[{"id":"MBID","score":100,"name":"Radiohead"}]}"""), "Radiohead") == Mbid, "MusicBrainz name search needs a confident, same-name hit");
var similarNames = MusicRadio.ParseSimilar(WithMbid("""[{"artist_mbid":"MBID","name":"Radiohead","score":99999},{"artist_mbid":"5b11f4ce-a62d-471e-81fc-a69a8278c7da","name":"Nirvana","score":10},{"artist_mbid":"9c9f1380-2516-4fc9-a3e6-f9f61941d090","name":"Muse <b>","score":20},{"artist_mbid":"bad","name":"Bad","score":30},{"artist_mbid":"9c9f1380-2516-4fc9-a3e6-f9f61941d090","name":"MUSE B","score":5}]"""), Mbid);
Check(similarNames.Select(a => a.Name).SequenceEqual(["Muse b", "Nirvana"]), "ListenBrainz similar artists are ranked, cleaned, deduplicated and exclude the artist itself");
Check(MusicRadio.ParseSimilar("""{"error":"x"}""").Count == 0, "a ListenBrainz error object means no similar artists");
Check(MusicRadio.ParseLastFm("""{"similarartists":{"artist":[{"name":"Muse","match":"0.5"},{"name":"Nirvana","match":"1"},{"name":"Odd","match":"NaN"},{"name":"Big","match":"7"}]}}""")
    .Select(a => a.Name).SequenceEqual(["Nirvana", "Muse"]), "Last.fm similar artists are ranked and bounded");
foreach (var host in new[] { "musicbrainz.org", "labs.api.listenbrainz.org", "ws.audioscrobbler.com" }) SafeHttp.Validate(new Uri($"https://{host}/x"), false);
Check(true, "radio services are known sites");
Check(MusicPaths.Part(new string('a', 79) + " b") == new string('a', 79) && MusicPaths.Part(new string('\uFFFD', 59) + "a é") == new string('\uFFFD', 59) + "a"
    && MusicPaths.Part(new string('a', 79) + ".b") == new string('a', 79), "a shortened path part never ends in a space or a dot");
using (var page = new StreamReader(typeof(Plugin).Assembly.GetManifestResourceStream("StreamFin.Configuration.html")!))
    Check(!page.ReadToEnd().Contains("${", StringComparison.Ordinal), "the settings page has no dollar-brace text, which Jellyfin would replace with a translation");
foreach (var (text, part) in new[] { (".. .", "_"), (". .", "_"), ("..", "_"), (".", "_"), ("  ", "_"), ("a/b\\c", "a_b_c"), ("../../etc", ".._.._etc"), ("Name.", "Name"), ("AC/DC", "AC_DC"), ("x\0y", "x_y") })
    Check(MusicPaths.Part(text) == part, "music path part " + text.Replace("\0", "NUL"));
Check(MusicPaths.Part(new string('é', 200)).Length == 80 && System.Text.Encoding.UTF8.GetByteCount(MusicPaths.Part(string.Concat(Enumerable.Repeat("😀", 100)))) <= 180
    && !char.IsHighSurrogate(MusicPaths.Part(string.Concat(Enumerable.Repeat("😀", 100)))[^1]), "music path parts stay short in characters and bytes without splitting a character");
var musicRoot = Path.Combine(Path.GetTempPath(), "streamfin-music");
string InMusic(params string[] parts) => Path.Combine([musicRoot, .. parts]);
Check(MusicPaths.Root("") is null && MusicPaths.Root("relative/music") is null && MusicPaths.Root(musicRoot + Path.DirectorySeparatorChar) == musicRoot
    && MusicPaths.Root(Path.Combine(Path.GetTempPath(), "x", "..", "streamfin-music")) == musicRoot, "the music library folder must be absolute and is normalised");
var savedAlbum = new MusicRelease("155102851176075264", "OK Computer", [new("155102851176075265", "Radiohead")], "ALBUM", new DateTime(1997, 7, 1), null, null, 12, []);
var albumFolder = MusicPaths.Album(musicRoot, savedAlbum);
Check(albumFolder == InMusic("Radiohead", "OK Computer (1997)"), "saved albums go under artist and album with the year");
Check(MusicPaths.Album(musicRoot, savedAlbum, edition: true) == InMusic("Radiohead", "OK Computer (1997) [075264]"), "a second edition of an album gets its own folder");
Check(MusicPaths.Album(musicRoot, savedAlbum with { Title = "..", Artists = [new("155102851176075265", "..")] }) == InMusic("_", ".. (1997)") && MusicPaths.Album(musicRoot, savedAlbum with { Title = "..", Date = null }) == InMusic("Radiohead", "_")
    && MusicPaths.Album(musicRoot, savedAlbum with { Date = null, Artists = [] }) == InMusic("Unknown artist", "OK Computer"), "album folders cannot climb out of the library folder");
var savedTrack = musicSearch.Tracks[0] with { Title = "Paranoid Android", Number = 2, Disc = 1 };
Check(MusicPaths.Track(albumFolder, savedTrack, false) == albumFolder + "/02 Paranoid Android.flac"
    && MusicPaths.Track(albumFolder, savedTrack with { Disc = 2, Title = "../x" }, true) == albumFolder + "/2-02 .._x.flac", "saved songs are numbered, with the disc when there are several");

if (args.Contains("--provider-live"))
{
    using var http = new SafeHttp();
    var heaven = new AnimeHeavenSource();
    var results = await heaven.SearchAsync("Cowboy Bebop", default);
    var series = results.Single(t => t.Title == "Cowboy Bebop");
    Console.WriteLine("Live matched title: " + series.Title + " / " + series.Id);
    var listed = await heaven.EpisodesAsync(series.Id, ordinary, default);
    Check(listed.Count == 26 && listed[0].Number == 1, "live AnimeHeaven title and episode listing");
    var gate = await AnimeHeavenPages.TextAsync(new Uri("https://animeheaven.me/gate.php"), default, headers: new Dictionary<string, string> { ["Cookie"] = "key=" + listed[0].Id, ["Referer"] = "https://animeheaven.me/anime.php" });
    foreach (System.Text.RegularExpressions.Match tag in System.Text.RegularExpressions.Regex.Matches(gate, "<source[^>]+>", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
    {
        var link = System.Text.RegularExpressions.Regex.Match(tag.Value, @"src=['""]([^'""]+)['""]").Groups[1].Value;
        if (Uri.TryCreate(link, UriKind.Absolute, out var parsed)) Console.WriteLine("Observed media destination: " + parsed.GetLeftPart(UriPartial.Path));
    }
    var video = AnimeHeavenSource.ParseVideos(gate)[0];
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    using var response = await http.OpenAsync(video.Url, true, timeout.Token, range: "bytes=0-1023", headers: video.Headers);
    Check(response.StatusCode == HttpStatusCode.PartialContent && response.Content.Headers.ContentType?.MediaType == "video/mp4", "live AnimeHeaven range request through SafeHttp");
    var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
    Check(bytes.Length == 1024, "live AnimeHeaven bounded video read");
    using var music = new MusicCatalog(http);
    var found = await music.SearchAsync("daft punk one more time", default);
    var hit = found.Tracks.First(t => t.Title == "One More Time");
    var album = await music.ReleaseAsync(hit.ReleaseId, default);
    Check(album.Tracks.Any(t => t.Id == hit.Id) && album.Tracks.Count > 5, "live music search and release");
    Check((await music.ArtistAsync(hit.Artists[0].Id, default)).Releases.Count > 5, "live music artist page");
    using var flacTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    using var flac = await http.OpenAsync(MusicCatalog.StreamUri(hit.Id), true, flacTimeout.Token, range: "bytes=0-65535");
    var head = await flac.Content.ReadAsByteArrayAsync(flacTimeout.Token);
    Check(flac.StatusCode == HttpStatusCode.PartialContent && head.Length == 65536 && head[..4].SequenceEqual("fLaC"u8.ToArray()), "live music stream is FLAC with byte ranges");
    using var radio = new MusicRadio(http, music);
    var daft = await music.ArtistAsync(hit.Artists[0].Id, default);
    Check(await radio.MbidAsync(daft, default) == "056e4f3e-d505-4dad-8ec1-d04f521cbb56", "live MusicBrainz ID from an ISRC");
    var mix = await radio.RadioAsync(daft.Id, 30, default);
    Check(mix.Count >= 10 && mix.SelectMany(t => t.Artists.Take(1)).Select(a => a.Id).Distinct().Count() >= 3, "live radio mixes the artist with similar ones from the catalog");
}
if (args.Contains("--import-live"))
{
    using var http = new SafeHttp();
    async Task<(string Name, List<ImportTrack> Tracks, bool More)> AppleAsync(string link)
    {
        var (kind, reference) = ImportReaders.Detect(link);
        Check(kind == ImportKind.AppleMusic, "live Apple Music link recognised: " + link);
        return ImportReaders.ParseAppleMusic(await http.TextAsync(new Uri("https://music.apple.com/" + reference), default, open: true));
    }
    var todays = await AppleAsync("https://music.apple.com/us/playlist/todays-todays/pl.f4d106fed2bd41149aaacabb233eb5eb");
    Check(todays.Tracks.Count >= 20 && todays.Tracks.All(t => t.Artist.Length > 0 && t.DurationMs > 0 && t.Album is not null) && !todays.More, "live Apple Music editorial playlist: every song has artist, album and length");
    var shared = await AppleAsync("https://music.apple.com/mx/playlist/banshee-on-the-moors/pl.u-xlyNJ23upBeE6Z");
    Check(shared.Tracks.Count > 10 && shared.Name.Length > 0, "live Apple Music shared user playlist");
    var abbey = await AppleAsync("https://music.apple.com/us/album/abbey-road-remastered/1441164426");
    Check(abbey.Tracks.Count is 17 or 18 && abbey.Tracks.All(t => t.Album == abbey.Name && t.Artist == "The Beatles"), "live Apple Music album");
    var long300 = await AppleAsync("https://music.apple.com/us/playlist/10-years-of-apple-music-top-songs/pl.c125e4b2998a4015abbe6b9ae90d5479");
    Check(long300.Tracks.Count == 300 && long300.More, "live Apple Music long playlist: the first 300 songs, and it says there are more");
    Console.WriteLine($"Live Apple Music: {todays.Name} {todays.Tracks.Count}, {shared.Name} {shared.Tracks.Count}, {abbey.Name} {abbey.Tracks.Count}, long {long300.Tracks.Count}");
}
if (args.Contains("--hls-live"))
{
    using var http = new SafeHttp();
    async Task<int> FirstSegmentAsync(ResolvedVideo video, string label)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var hlsLinks = new HlsLinks();
        var text = await http.TextAsync(video.Url, timeout.Token, headers: video.Headers, open: true);
        var variantUrl = video.Url;
        if (Hls.IsMaster(text))
        {
            var rewritten = Hls.RewriteMaster(text, video.Url, hlsLinks);
            variantUrl = hlsLinks.Get(Hls.FirstVariant(rewritten))!;
            Console.WriteLine($"{label}: master ok, best variant {variantUrl.Host}");
        }
        var mediaText = await http.TextAsync(variantUrl, timeout.Token, headers: video.Headers, open: true);
        var relayed = Hls.RewriteMedia(mediaText, variantUrl, hlsLinks);
        foreach (var line in relayed.Split('\n').Where(l => l.Length > 0 && !l.StartsWith('#')).Take(5))
        {
            var segment = hlsLinks.Get(int.Parse(line[..line.IndexOf('.')]))!;
            using var response = await http.OpenAsync(segment, true, timeout.Token, headers: video.Headers, open: true);
            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
            var bytes = new byte[188];
            bytes = bytes[..await body.ReadAtLeastAsync(bytes, bytes.Length, false, timeout.Token)];
            Console.WriteLine($"{label}: {Hls.Duration(mediaText):0}s, segment {(int)response.StatusCode} from {segment.Host}, {bytes.Length} bytes, subtitles {video.Subtitles?.Count ?? 0}");
            if (response.IsSuccessStatusCode && bytes.Length > 0) return bytes[0];
        }
        return -1;
    }
    var zokoLive = await new HiAnimeSource(http).ResolveAsync("52991-1", default);
    Check(await FirstSegmentAsync(zokoLive[0], "HiAnime Frieren 1") == 0x47 && zokoLive[0].Subtitles![0].Language == "en", "live HiAnime playlist, segment and English subtitles");
    using var flix = new FlixSource(http);
    var obesity = new Film(1290938, FilmKind.Movie, "South Park: The End of Obesity", 2024, "", null, null, false);
    var movieLive = await flix.ResolveAsync(obesity, null, null, default);
    Check(!movieLive[0].Hls || await FirstSegmentAsync(movieLive[0], "FlixHQ movie") >= 0, "live FlixHQ movie resolves");
    var showLive = await flix.ResolveAsync(new Film(2190, FilmKind.Tv, "South Park", 1997, "", null, null, false), 1, 1, default);
    Check(!showLive[0].Hls || await FirstSegmentAsync(showLive[0], "FlixHQ South Park S01E01") >= 0, "live FlixHQ episode resolves");
}
// Round 2: catalog-page search rules, the cache registry, and the online search default.
Check(CatalogSearch.IsCatalog("catalog/popular/1") && CatalogSearch.IsCatalog("list/tv/3") && !CatalogSearch.IsCatalog("search") && !CatalogSearch.IsCatalog("episode/x/1/y"),
    "catalog pages are recognised, other folders are not");
Check(CatalogSearch.Kinds(true, [], []).SequenceEqual([BaseItemKind.Series]), "an anime catalog search returns series only");
Check(CatalogSearch.Kinds(false, [], []).SequenceEqual([BaseItemKind.Movie, BaseItemKind.Series]), "a movie and TV search returns movies and series");
Check(CatalogSearch.Kinds(false, [BaseItemKind.Movie], []).SequenceEqual([BaseItemKind.Movie]), "a row asking only for movies gets movies");
Check(CatalogSearch.Kinds(false, [BaseItemKind.Series], [BaseItemKind.Movie]).SequenceEqual([BaseItemKind.Series]), "a row excluding movies gets no movies");
Check(CatalogSearch.Kinds(true, [BaseItemKind.Movie], []).Length == 0, "an anime catalog never returns movies");
Check(new Configuration().OnlineSearch, "online search results are on by default");
var registered = new MemoryCache(new MemoryCacheOptions { SizeLimit = 10 });
CacheRegistry.Track("Test cache", registered).Set("a", 1, new MemoryCacheEntryOptions { Size = 1 });
Check(CacheRegistry.Status().Any(s => s.Name == "Test cache" && s.Entries == 1), "a named cache is listed with its entry count");
var filled = new FreshCache<string>(_ => true, 10, name: "Test fresh");
await filled.GetAsync("key", TimeSpan.FromMinutes(5), _ => Task.FromResult("value"), default);
Check(CacheRegistry.Status().Any(s => s.Name == "Test fresh" && s.Entries == 1), "a fresh cache is listed once it holds an answer");
CacheRegistry.ClearAll();
Check(registered.Count == 0 && CacheRegistry.Status().Single(s => s.Name == "Test fresh").Entries == 0, "clearing empties every registered cache");
filled.Dispose();
registered.Dispose();
// 0.14.0.0 fixes: padded episode links on flixhqz.net, and the online search switch.
var house = new[] { new Uri("https://flixhqz.net/episode/house-2004-watch-online/s01-e01/"), new Uri("https://flixhqz.net/episode/house-2004-watch-online/s01-e10/"), new Uri("https://flixhqz.net/episode/house-2004-watch-online/s02-e01/") };
Check(FlixSource.WatchEpisode(house, 1, 1)?.AbsolutePath.EndsWith("s01-e01/", StringComparison.Ordinal) == true, "a padded episode link (s01-e01) is found for season 1 episode 1");
Check(FlixSource.WatchEpisode(house, 1, 10)?.AbsolutePath.EndsWith("s01-e10/", StringComparison.Ordinal) == true, "episode 10 is not confused with episode 1");
Check(FlixSource.WatchEpisode(house, 2, 1)?.AbsolutePath.EndsWith("s02-e01/", StringComparison.Ordinal) == true, "season 2 episode 1 is found");
Check(FlixSource.WatchEpisode(house, 3, 1) is null, "a missing season gives no link");
Check(FlixSource.WatchEpisode([new Uri("https://flixhqz.net/episode/x/s1-e1/")], 1, 1) is not null, "unpadded links still match");
Check(AnimeChannel.AlternateSeason("zoko") == 101 && AnimeChannel.AlternateSeason("animegg") == 102 && AnimeChannel.AlternateSeason("animeheaven") == 103,
    "other sources and status rows are numbered 101 and up, never Season 1");
// Movies & TV sources after FlixHQ: Vidly, keyed by TMDB id.
var dxd = new Film(45950, FilmKind.Tv, "High School DxD", 2012, "", null, null, false);
Check(VidlySource.Path(dxd, 3, 2) == "tv/45950/3/2" && VidlySource.Path(new Film(27205, FilmKind.Movie, "Inception", 2010, "", null, null, false), null, null) == "movie/27205",
    "Vidly pages are addressed by TMDB id, season and episode");
Check(VidlySource.StreamFrom("<head><link rel=\"preload\" as=\"fetch\" href=\"https://bridge.example.dev/?url=a%2Fmaster.m3u8&amp;Policy=x&amp;Signature=y\"></head>")?.Query
    == "?url=a%2Fmaster.m3u8&Policy=x&Signature=y", "the preloaded playlist is found and its &amp; decoded");
Check(VidlySource.StreamFrom("<link rel=\"preload\" href=\"https://x.example/font.woff2\"><link rel=\"stylesheet\" href=\"https://x.example/a.m3u8\">") is null
    && VidlySource.StreamFrom("<link rel=\"preload\" href=\"http://x.example/a.m3u8\">") is null, "a page without a preloaded https playlist means the title is not there");
var vidlySubs = VidlySource.SubtitlesFrom("{\"subtitles\":[{\"url\":\"https://cache.example/v1/vtt/tv/1/1/1/English Hi.vtt\",\"lang\":\"en\",\"label\":\"English (HI)\"},"
    + "{\"url\":\"https://cache.example/fr.vtt\",\"lang\":\"fr\",\"label\":\"French\"},{\"url\":\"http://cache.example/en.vtt\",\"lang\":\"en\",\"label\":\"English\"}]}");
Check(vidlySubs.Count == 1 && vidlySubs[0].Url.AbsolutePath.EndsWith("English%20Hi.vtt", StringComparison.Ordinal), "only English https subtitle tracks are kept, with spaces escaped");
Check(VidlySource.SubtitlesFrom("{}").Count == 0, "no subtitle list means no tracks");
Check(FilmSources.Order.SequenceEqual(["flix", "astra", "vidrift", "vidly", "vidbolt", "rive", "punkflix"])
    && new Configuration() is { FilmVidly: true, FilmAstra: true, FilmVidBolt: true, FilmPunkflix: true, FilmVidRift: true, FilmRive: true, FilmMaxHeight: 0, FilmPreferH264: true },
    "seven Movies & TV sources, all on by default, best quality first with H.264 preferred");
var astraKey = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
var astraNonce = Enumerable.Range(40, 12).Select(i => (byte)i).ToArray();
var astraPlain = Encoding.UTF8.GetBytes("https://stream.example/master.m3u8?k=1");
var astraCipher = new byte[astraPlain.Length];
var astraTag = new byte[16];
using (var gcm = new System.Security.Cryptography.AesGcm(astraKey, 16)) gcm.Encrypt(astraNonce, astraPlain, astraCipher, astraTag);
var astraSealed = "as_" + Convert.ToHexString([.. astraNonce, .. astraCipher, .. astraTag]).ToLowerInvariant();
Check(AstraSource.Decrypt(astraSealed, astraKey)?.AbsoluteUri == "https://stream.example/master.m3u8?k=1", "an Astra stream address decrypts with its key");
Check(AstraSource.Decrypt(astraSealed) is null && AstraSource.Decrypt("as_zz") is null && AstraSource.Decrypt("plain") is null, "a wrong key or a malformed address gives no stream");
Check(AstraSource.SealedFrom("{\"sources\":{\"Astra\":{\"type\":\"hls\",\"url\":\"as_00\"}}}") == "as_00" && AstraSource.SealedFrom("{\"sources\":{}}") is null, "the sealed address is read from Astra's answer");
Check(AstraSource.Query(dxd, 3, 2) == "?tmdbId=45950&type=tv&seasonId=3&episodeId=2", "Astra is asked by TMDB id, season and episode");
Check(VidBoltSource.StreamFrom("{\"stream\":{\"sources\":[{\"url\":\"https://x.example/index_preview.m3u8\",\"kind\":\"hls\"},{\"url\":\"https://x.example/v/1\",\"kind\":\"hls\"}]}}")?.AbsolutePath == "/v/1"
    && VidBoltSource.StreamFrom("{\"stream\":null}") is null && VidBoltSource.Query(dxd, 1, 1).EndsWith("&hevc=0", StringComparison.Ordinal), "VidBolt skips preview clips and asks for H.264");
var punk = PunkflixSource.Parse("{\"stream\":{\"hls\":\"https://media.example/s/1/index.m3u8\"},\"subtitles\":[{\"language\":\"eng\",\"url\":\"https://media.example/en.vtt\"},{\"language\":\"hin\",\"url\":\"https://media.example/hi.vtt\"}]}");
Check(punk.Stream?.AbsolutePath == "/s/1/index.m3u8" && punk.Subtitles.Count == 1 && PunkflixSource.Parse("{\"error\":\"series not found\"}").Stream is null,
    "Punkflix gives its HLS address and English subtitles, and nothing for a missing title");
var tsAsMp4 = Hls.RewriteMedia("#EXTM3U\n#EXTINF:5,\nhttps://edge.example.top/mp4-proxy.mp4?data=1\n", new Uri("https://cdn.example.top/a.m3u8"), new HlsLinks());
var realFmp4 = Hls.RewriteMedia("#EXTM3U\n#EXT-X-MAP:URI=\"init.mp4\"\n#EXTINF:5,\nseg1.m4s\n", new Uri("https://cdn.example.top/a.m3u8"), new HlsLinks());
Check(tsAsMp4.Contains(".ts\n", StringComparison.Ordinal) && !tsAsMp4.Contains(".mp4", StringComparison.Ordinal) && realFmp4.Contains(".m4s", StringComparison.Ordinal) && realFmp4.Contains(".mp4", StringComparison.Ordinal),
    "segments without an init map are named .ts even when the host calls them .mp4; real fMP4 keeps its names");
// Yearly music history and recap.
MusicTrack RecapTrack(string id, string artist, string release, int ms = 180_000) => new(id, "Song " + id, [new MusicArtistRef("a" + artist, "Artist " + artist)], release, null, ms, null, false, null, null);
var recapPlays = new List<MusicPlay>
{
    new(RecapTrack("1", "x", "r1"), "Album 1", new DateTime(2026, 3, 1, 10, 0, 0, DateTimeKind.Utc)),
    new(RecapTrack("1", "x", "r1"), "Album 1", new DateTime(2026, 3, 2, 10, 0, 0, DateTimeKind.Utc)),
    new(RecapTrack("2", "y", "r2"), "Album 2", new DateTime(2026, 3, 3, 10, 0, 0, DateTimeKind.Utc)),
    new(RecapTrack("2", "y", "r2"), "Album 2", new DateTime(2026, 7, 3, 10, 0, 0, DateTimeKind.Utc)),
    new(RecapTrack("1", "x", "r1"), "Album 1", new DateTime(2026, 8, 3, 10, 0, 0, DateTimeKind.Utc)),
    new(RecapTrack("3", "x", "r1"), "Album 1", new DateTime(2025, 12, 31, 23, 0, 0, DateTimeKind.Utc)),
};
var recap2026 = MusicRecap.Build(2026, recapPlays);
Check(recap2026 is { Plays: 5, Minutes: 15, Songs: 2, Artists: 2, TopMonth: "March" } && recap2026.TopSongs[0] is { Track.Id: "1", Plays: 3 }
    && recap2026.TopArtists[0] is { Artist.Id: "ax", Plays: 3 } && recap2026.TopAlbums[0] is { ReleaseId: "r1", Plays: 3 }, "a year's recap counts plays, minutes, top songs, artists, albums and the busiest month");
Check(MusicRecap.Build(2024, recapPlays).Summary.StartsWith("Nothing played yet", StringComparison.Ordinal) && recap2026.Summary.Contains("5 plays, 15 minutes, 2 songs by 2 artists. Most played: Song 1 (3 plays).", StringComparison.Ordinal) && MusicRecap.Count(1, "album") == "1 album",
    "the recap summary reads well for an empty and a full year");
var historyRoot = Path.Combine(Path.GetTempPath(), "streamfin-history-" + Guid.NewGuid().ToString("N"));
try
{
    var history = new MusicHistory(historyRoot) { Since = DateTime.MinValue };
    var listener = Guid.NewGuid();
    await history.AppendAsync(listener, recapPlays, default);
    await File.AppendAllTextAsync(Path.Combine(historyRoot, listener.ToString("N"), "2026.jsonl"), "{broken\n");
    Check((await history.ReadAsync(listener, 2026, default)).Count == 5 && (await history.ReadAsync(listener, 2025, default)).Count == 1
        && history.Years(listener).SequenceEqual([2026, 2025]), "plays are kept per year, and a damaged line does not lose the rest");
    var spammer = Guid.NewGuid();
    var strict = new MusicHistory(historyRoot);
    var played = recapPlays[0].Track;
    await strict.AppendAsync(spammer, [new(played, "A", new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)), new(played, "A", DateTime.UtcNow.AddDays(-400)), new(played, "A", DateTime.UtcNow.AddDays(3)), new(played, "A", DateTime.UtcNow)], default);
    Check(strict.Years(spammer).SequenceEqual([DateTime.UtcNow.Year]) && (await strict.ReadAsync(spammer, DateTime.UtcNow.Year, default)).Count == 1,
        "plays from years back or the future are not recorded, so a client cannot write a file for every year");
    await strict.AppendAsync(spammer, Enumerable.Range(0, MusicHistory.PlaysPerWindow + 50).Select(_ => new MusicPlay(played, "A", DateTime.UtcNow)).ToArray(), default);
    Check((await strict.ReadAsync(spammer, DateTime.UtcNow.Year, default)).Count == MusicHistory.PlaysPerWindow, "a client sending plays in a loop is held to a budget");
}
finally { if (Directory.Exists(historyRoot)) Directory.Delete(historyRoot, true); }
// The StreamFin entry (hub) and library links.
Check(new Configuration().StreamingNavigationMode == "Channels" && new Configuration().StreamingLibraryLinks.Count == 0, "existing installs keep the separate channels and no library links");
Check(StreamingNavigation.NormalizeMode("Hub") == "Hub" && StreamingNavigation.NormalizeMode("Both") == "Both"
    && new string?[] { null, "", "Channels", "hub", "other" }.All(m => StreamingNavigation.NormalizeMode(m) == "Channels"), "unknown layouts fall back to separate channels");
Check(new HubChannel().Name == "StreamFin", "the hub's name, which fixes its id, is StreamFin");
Check(StreamingNavigation.Target("films")?.Folder is null && StreamingNavigation.Target("movies")?.Folder == "list/movies/1" && StreamingNavigation.Target("tv")?.Folder == "list/tv/1"
    && StreamingNavigation.Target("anime")?.Channel == "Anime" && StreamingNavigation.Target("nope") is null, "hub folders and library links lead to the right channel folder");
Check(LibraryStreamingLinks.Categories.All(c => StreamingNavigation.Target(c) is not null), "every library link category has a target");
var hubChannel = new HubChannel();
Check(!hubChannel.IsEnabledFor(Guid.NewGuid().ToString()) && !hubChannel.IsEnabledFor("invalid"), "the hub is hidden while it is not chosen or for unknown users");
Check((await hubChannel.GetChannelItems(new MediaBrowser.Controller.Channels.InternalChannelItemQuery { UserId = Guid.Empty }, default)).Items.Count == 0, "a hub that is not chosen lists nothing");
Check(LibraryStreamingLinks.NativePage(0, 20) == (0, 19) && LibraryStreamingLinks.NativePage(20, 20) == (19, 20)
    && LibraryStreamingLinks.NativePage(0, 1) == (0, 0) && LibraryStreamingLinks.NativePage(0, null) == (0, null), "the link takes the first row and later pages shift by one");
var libraryItems = Enumerable.Range(0, 49).ToArray();
var seenItems = new List<int>();
for (var start = 0; start < libraryItems.Length + 1; start += 7)
{
    var nativePage = LibraryStreamingLinks.NativePage(start, 7);
    seenItems.AddRange(libraryItems.Skip(nativePage.Start).Take(nativePage.Limit!.Value));
}
Check(seenItems.SequenceEqual(libraryItems), "paging a library with a link never skips or repeats its own items");
await PlaybackChecks.RunAsync();
await SharedChecks.RunAsync();
FilmSourceChecks.Run();
MetadataChecks.Run();
await ImportChecks.RunAsync();
Console.WriteLine($"{Harness.Count} checks passed.");

sealed class SiteFake(string id, IReadOnlyList<SourceTitle> titles, IReadOnlyList<SourceEpisode> episodes, Func<string, IReadOnlyList<ResolvedVideo>> resolve) : IAnimeSource
{
    public string Id => id;
    public string Name => id;
    public Task<IReadOnlyList<SourceTitle>> SearchAsync(string title, CancellationToken ct) => Task.FromResult(titles);
    public Task<IReadOnlyList<SourceEpisode>> EpisodesAsync(string seriesId, Anime anime, CancellationToken ct) => Task.FromResult(episodes);
    public Task<IReadOnlyList<ResolvedVideo>> ResolveAsync(string episodeId, CancellationToken ct) => Task.FromResult(resolve(episodeId));
}

sealed class FakeSource(Func<string, CancellationToken, Task<IReadOnlyList<SourceTitle>>> search) : IAnimeSource
{
    public string Id => "fake";
    public string Name => "Fake";
    public Task<IReadOnlyList<SourceTitle>> SearchAsync(string title, CancellationToken ct) => search(title, ct);
    public Task<IReadOnlyList<SourceEpisode>> EpisodesAsync(string id, Anime anime, CancellationToken ct) => throw new NotSupportedException();
    public Task<IReadOnlyList<ResolvedVideo>> ResolveAsync(string id, CancellationToken ct) => throw new NotSupportedException();
}
