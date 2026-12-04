using System.Text;
using StreamFin;
using static Harness;

// Playlist import: what a paste is, each source's reader, and where an imported playlist came from.
static class ImportChecks
{
    public static async Task RunAsync()
    {
        const string id = "37i9dQZF1DX4UtSsGT1Sbe";
        Check(ImportReaders.Detect("https://open.spotify.com/playlist/" + id + "?si=x") == (ImportKind.SpotifyPlaylist, id)
            && ImportReaders.Detect("https://open.spotify.com/intl-de/album/" + id) == (ImportKind.SpotifyAlbum, id)
            && ImportReaders.Detect("spotify:playlist:" + id) == (ImportKind.SpotifyPlaylist, id)
            && ImportReaders.Detect("https://music.youtube.com/playlist?list=PLabcdefghij12") == (ImportKind.YouTube, "PLabcdefghij12")
            && ImportReaders.Detect("https://www.deezer.com/fr/playlist/908622995") == (ImportKind.Deezer, "908622995"),
            "playlist links from Spotify, YouTube Music and Deezer are recognised");
        Check(ImportReaders.Detect("https://open.spotify.com/track/4uLU6hMCjMI75M1A2tKUQC\nhttps://open.spotify.com/track/7GhIk7Il098yCjg4BQjzvb").Kind == ImportKind.SpotifyTracks
            && ImportReaders.Detect("Track Name,Artist Name(s)\nOne,Two").Kind == ImportKind.Csv && ImportReaders.Detect("Daft Punk - One More Time").Kind == ImportKind.Text
            && ImportReaders.Detect("https://example.com/whatever").Kind == ImportKind.None && ImportReaders.Detect("  ").Kind == ImportKind.None,
            "copied Spotify songs, a CSV, a song list and anything else are told apart");
        Check(ImportReaders.FromSource(ImportReaders.SourceOf(ImportKind.SpotifyAlbum, id)) == (ImportKind.SpotifyAlbum, id)
            && ImportReaders.FromSource("deezer:908622995") == (ImportKind.Deezer, "908622995") && ImportReaders.FromSource("youtube:PLabcdefghij12") == (ImportKind.YouTube, "PLabcdefghij12")
            && ImportReaders.FromSource("spotify:track:" + id) is null && ImportReaders.FromSource("deezer:../x") is null && ImportReaders.FromSource(null) is null
            && ImportReaders.SourceOf(ImportKind.Text, "") is null, "only playlists read from a link can be read again, and a stored source is checked");

        var embed = "<html><script id=\"__NEXT_DATA__\" type=\"application/json\">{\"props\":{\"pageProps\":{\"state\":{\"data\":{\"entity\":{\"name\":\"All Out 80s\",\"trackList\":["
            + "{\"title\":\"Thriller\",\"subtitle\":\"Michael Jackson\",\"duration\":358807},{\"title\":\"September\",\"subtitle\":\"Earth, Wind & Fire\",\"duration\":215000},{\"title\":\"Under Pressure\",\"subtitle\":\"Queen,\\u00a0David Bowie\",\"duration\":248440},{\"title\":\"\",\"subtitle\":\"x\"}]}}}}}}</script></html>";
        var (name, tracks) = ImportReaders.ParseSpotifyEmbed(embed);
        Check(name == "All Out 80s" && tracks is [{ Title: "Thriller", Artist: "Michael Jackson", DurationMs: 358807 }, { Artist: "Earth, Wind & Fire" }, { Artist: "Queen" }],
            "Spotify's embed page gives each song with its first artist (a name with a comma kept whole) and length");
        var state = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"content\":{\"totalCount\":150,\"items\":[]}}"));
        Check(ImportReaders.SpotifyTotal("<script id=\"initialState\" type=\"text/plain\">" + state + "</script>") == 150 && ImportReaders.SpotifyTotal("<html></html>") is null,
            "the playlist page says how many songs there really are");
        Check(ImportReaders.SpotifyEmbedToken("<script id=\"__NEXT_DATA__\" type=\"application/json\">{\"props\":{\"pageProps\":{\"state\":{\"settings\":{\"session\":{\"accessToken\":\"BQabcdefghijklmnopqrstuvwxyz_-0123\",\"isAnonymous\":true}}}}}}</script>") == "BQabcdefghijklmnopqrstuvwxyz_-0123"
            && ImportReaders.SpotifyEmbedToken("<script id=\"__NEXT_DATA__\" type=\"application/json\">{\"props\":{\"pageProps\":{\"state\":{\"settings\":{\"session\":{\"accessToken\":\"a b\\\"x\"}}}}}}</script>") is null
            && ImportReaders.SpotifyEmbedToken("<script id=\"__NEXT_DATA__\">{broken</script>") is null && ImportReaders.SpotifyEmbedToken("<html></html>") is null,
            "the embed page's anonymous token is taken only when it looks like one");
        static string Item(string type, string name, string artist, int ms) => $"{{\"itemV2\":{{\"__typename\":\"TrackResponseWrapper\",\"data\":{{\"__typename\":\"{type}\",\"name\":\"{name}\",\"artists\":{{\"items\":[{{\"profile\":{{\"name\":\"{artist}\"}}}}]}},\"albumOfTrack\":{{\"name\":\"Album\"}},\"trackDuration\":{{\"totalMilliseconds\":{ms}}}}}}}}}";
        var player = "{\"data\":{\"playlistV2\":{\"content\":{\"totalCount\":250,\"items\":[" + Item("Track", "Truly", "Riko Azuna", 233_000) + "," + Item("Episode", "A podcast", "Host", 1) + ","
            + Item("Track", "No artist", "", 1000) + ",{\"itemV2\":{\"__typename\":\"NotFound\"}},7," + Item("Track", "ハレルヤ", "Mai Kuraki", 207_000) + "]}}}}";
        Check(ImportReaders.ParseSpotifyPlaylistPage(player) is ({ Count: 2 } songs, 250, 6, null) && songs[0] is { Title: "Truly", Artist: "Riko Azuna", Album: "Album", DurationMs: 233_000 } && songs[1].Title == "ハレルヤ",
            "a page from Spotify's player API gives its songs in order (no episodes, unplayable or unnamed items) and the playlist's size");
        Reject(() => ImportReaders.ParseSpotifyPlaylistPage("{\"errors\":[{\"message\":\"PersistedQueryNotFound\"}]}"), "a retired saved query is a readable error, so the import falls back to 100 songs");
        Reject(() => ImportReaders.ParseSpotifyPlaylistPage("{\"data\":{\"playlistV2\":{\"__typename\":\"NotFound\",\"message\":\"not found\"}}}"), "a playlist the player API cannot find is refused");
        // Paging, with pages made up here: n songs from offset, the count the page gives (null leaves it out) and where it says it starts.
        static string Page(int offset, int n, int? total, int? says = null) => "{\"data\":{\"playlistV2\":{\"content\":{" + (total is { } t ? $"\"totalCount\":{t}," : "")
            + $"\"pagingInfo\":{{\"limit\":100,\"offset\":{says ?? offset}}},\"items\":[" + string.Join(",", Enumerable.Range(offset, n).Select(i => Item("Track", "Song " + i, "Artist", 200_000))) + "]}}}}";
        async Task<(List<ImportTrack> Tracks, int Total, bool Complete, List<int> Asked)> Pages(Func<int, string> answer, CancellationToken ct = default)
        {
            var asked = new List<int>();
            var (tracks, total, complete) = await ImportReaders.ReadSpotifyPagesAsync(offset => { asked.Add(offset); return Task.FromResult(answer(offset)); }, ct);
            return (tracks, total, complete, asked);
        }
        var three = await Pages(offset => Page(offset, Math.Min(100, 250 - offset), 250));
        Check(three is { Total: 250, Complete: true, Tracks.Count: 250, Asked: [0, 100, 200] } && three.Tracks[249].Title == "Song 249",
            "a long playlist is read page by page, in order, and no page past its end is asked for");
        var uncounted = await Pages(offset => Page(offset, offset < 200 ? 100 : 40, null));
        Check(uncounted is { Tracks.Count: 240, Complete: true, Asked: [0, 100, 200] }, "without a count, a short page ends the playlist");
        var exact = await Pages(offset => Page(offset, offset == 0 ? 100 : 0, 100));
        Check(exact is { Tracks.Count: 100, Complete: true, Asked: [0] }, "a playlist of exactly 100 songs takes one page");
        var stuck = await Pages(_ => Page(0, 100, 300));
        Check(stuck is { Tracks.Count: 100, Complete: false, Asked: [0, 100] }, "a page that starts somewhere else than asked stops the read instead of copying songs");
        var broken = await Pages(offset => offset == 100 ? throw new HttpRequestException("reset") : Page(offset, 100, 300));
        Check(broken is { Tracks.Count: 100, Total: 300, Complete: false }, "a page failing after the first keeps what was read and says it is incomplete");
        Check(await ThrowsAsync(() => Pages(_ => "{\"errors\":[{\"message\":\"PersistedQueryNotFound\"}]}")) is ProviderException
            && await ThrowsAsync(() => Pages(_ => throw new HttpRequestException("down"))) is HttpRequestException, "the first page failing fails the read, so the embed's songs are used");
        var endless = await Pages(offset => Page(offset, 100, 100_000));
        Check(endless.Tracks.Count == ImportReaders.TrackLimit && endless.Asked.Count == ImportReaders.TrackLimit / 100 && endless.Complete, "a huge playlist stops at the playlist limit");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            Check(await ThrowsAsync(() => Pages(offset => offset == 0 ? Page(0, 100, 300) : throw new TaskCanceledException(), cancelled.Token)) is TaskCanceledException,
                "an import that is stopped stops reading, rather than keeping a part as if Spotify failed");
        }
        var page = "<meta property=\"og:title\" content=\"Never Gonna Give You Up\"/><meta property=\"og:description\" content=\"Rick Astley · Whenever You Need Somebody · Song · 1987\"/>"
            + "<meta name=\"music:duration\" content=\"214\"/><meta name=\"music:musician_description\" content=\"Rick Astley\"/>";
        Check(ImportReaders.ParseSpotifyTrackPage(page) is { Title: "Never Gonna Give You Up", Artist: "Rick Astley", Album: "Whenever You Need Somebody", DurationMs: 214000 }
            && ImportReaders.ParseSpotifyTrackPage("<html></html>") is null, "a Spotify song page names the song, artist, album and length");
        Check(ImportReaders.SpotifyTrackIds("https://open.spotify.com/track/4uLU6hMCjMI75M1A2tKUQC?si=1\nspotify:track:7GhIk7Il098yCjg4BQjzvb\nhttps://open.spotify.com/track/4uLU6hMCjMI75M1A2tKUQC").Count == 2,
            "copied songs are read once each, in order");

        var (ytName, yt) = ImportReaders.ParseYouTube("Road trip\tGet Lucky\tDaft Punk - Topic\t248.0\nRoad trip\tRick Astley - Never Gonna Give You Up (Official Music Video)\tRick Astley\t213\n"
            + "Road trip\t[Private video]\tNA\tNA\nbroken line\nRoad trip\tAlfaaz | Hamza Malik x Zain Zohaib | Official Visualiser\tHamza Malik\t186\n"
            + "Road trip\tKAROL G, Judeline - BbY WOW (Visualizer)\tKAROL G\t226\n");
        Check(ytName == "Road trip" && yt is [{ Title: "Get Lucky", Artist: "Daft Punk", DurationMs: 248000 }, { Title: "Never Gonna Give You Up", Artist: "Rick Astley" },
                { Title: "Alfaaz", Artist: "Hamza Malik" }, { Title: "BbY WOW", Artist: "KAROL G, Judeline" }],
            "YouTube Music songs take the artist from the Topic channel, videos from \"Artist - Title\" or the channel, without extras after \"|\" or video words");
        var (dz, more) = ImportReaders.ParseDeezerTracks("{\"data\":[{\"title\":\"Hey Jude\",\"isrc\":\"gbum71505902\",\"duration\":429,\"artist\":{\"name\":\"The Beatles\"},\"album\":{\"title\":\"1\"}}],\"next\":\"https://api.deezer.com/x\"}");
        Check(dz is [{ Title: "Hey Jude", Artist: "The Beatles", Isrc: "GBUM71505902", DurationMs: 429000 }] && more, "a Deezer playlist page gives songs with their ISRC and whether more follow");
        Reject(() => ImportReaders.ParseDeezerTracks("{\"error\":{\"type\":\"DataException\"}}"), "a private or missing Deezer playlist says so");
        Reject(() => ImportReaders.ParseDeezerTracks("\"Track\""), "a Deezer answer that is not an object is refused cleanly");
        Check(ImportReaders.ParseDeezerTracks("{\"data\":[\"x\",{\"title\":\"Hey Jude\",\"artist\":{\"name\":\"The Beatles\"}}]}").Tracks is [{ Title: "Hey Jude" }], "a Deezer list skips entries that are not songs");

        Check(ImportReaders.ParseText("1. Daft Punk - One More Time\nQueen – Bohemian Rhapsody\njust a title\n\n") is [{ Artist: "Daft Punk", Title: "One More Time" }, { Artist: "Queen", Title: "Bohemian Rhapsody" }],
            "a song list reads \"Artist - Title\" lines, with numbering or an en dash, and skips lines without both");
        var exportify = "\"Track URI\",\"Track Name\",\"Artist Name(s)\",\"Album Name\",\"Duration (ms)\",\"ISRC\"\n\"spotify:track:x\",\"Song, With Comma\",\"Artist A,Artist B\",\"Album\",\"215000\",\"usrc17607839\"";
        Check(ImportReaders.ParseCsv(exportify) is [{ Title: "Song, With Comma", Artist: "Artist A,Artist B", Album: "Album", DurationMs: 215000, Isrc: "USRC17607839" }],
            "an Exportify CSV keeps quoted commas, the artist line whole (matching tries its first artist), the length and the ISRC");
        Check(ImportReaders.ParseCsv("Track name;Artist name\nHello, Goodbye;The Beatles\nSeptember;Earth, Wind & Fire") is [{ Title: "Hello, Goodbye", Artist: "The Beatles" }, { Artist: "Earth, Wind & Fire" }]
            && ImportReaders.Detect("Track name;Artist name\nHello, Goodbye;The Beatles").Kind == ImportKind.Csv, "a semicolon CSV keeps commas inside its cells");
        Check(ImportReaders.ParseCsv("﻿Track name;Artist name;Album\nOne;Two;Three") is [{ Title: "One", Artist: "Two", Album: "Three" }]
            && ImportReaders.ParseCsv("Something,Else\n1,2").Count == 0, "a semicolon CSV with a byte order mark works, and a CSV without song columns gives nothing");

        var export = ImportReaders.ParseSpotifyExport("{\"playlists\":[{\"name\":\"Gym\",\"items\":[{\"track\":{\"trackName\":\"Stronger\",\"artistName\":\"Kanye West\",\"albumName\":\"Graduation\"}},{\"episode\":{}}]}],"
            + "\"tracks\":[{\"artist\":\"Queen\",\"album\":\"A Night at the Opera\",\"track\":\"Bohemian Rhapsody\"}]}");
        Check(export is [{ Name: "Gym", Tracks: [{ Title: "Stronger", Artist: "Kanye West" }] }, { Name: "Liked Songs", Tracks: [{ Title: "Bohemian Rhapsody" }] }],
            "Spotify's data export gives each playlist and Liked Songs");
        Reject(() => ImportReaders.ParseSpotifyExport("{\"something\":1}"), "a file that is not a Spotify export says what file to use");
        Reject(() => ImportReaders.ParseSpotifyExport("[{\"endTime\":\"2024-01-01\",\"trackName\":\"x\"}]"), "Spotify's streaming history (an array) is refused with the same message, not an error");

        const string applePlaylist = "pl.f4d106fed2bd41149aaacabb233eb5eb";
        Check(ImportReaders.Detect("https://music.apple.com/us/playlist/todays-hits/" + applePlaylist) == (ImportKind.AppleMusic, "us/playlist/" + applePlaylist)
            && ImportReaders.Detect("https://music.apple.com/GB/playlist/banshee-on-the-moors/pl.u-xlyNJ23upBeE6Z?l=en-GB") == (ImportKind.AppleMusic, "gb/playlist/pl.u-xlyNJ23upBeE6Z")
            && ImportReaders.Detect("https://music.apple.com/us/album/abbey-road-remastered/1441164426") == (ImportKind.AppleMusic, "us/album/1441164426")
            && ImportReaders.Detect("https://music.apple.com/us/playlist/" + applePlaylist) == (ImportKind.AppleMusic, "us/playlist/" + applePlaylist)
            && ImportReaders.Detect("https://music.apple.com/us/album/come-together/1441164426?i=1441164430").Kind == ImportKind.None
            && ImportReaders.Detect("https://music.apple.com/us/playlist/x/1441164426").Kind == ImportKind.None
            && ImportReaders.Detect("https://music.apple.com/us/playlist/x/pl.U-xlyNJ23upBeE6Z").Kind == ImportKind.None
            && ImportReaders.Detect("https://evil.example/music.apple.com/us/playlist/x/" + applePlaylist).Kind == ImportKind.None,
            "Apple Music playlist (Apple's and shared user ones) and album links are recognised, not a single song's link or a look-alike address");
        Check(ImportReaders.FromSource(ImportReaders.SourceOf(ImportKind.AppleMusic, "us/playlist/" + applePlaylist)) == (ImportKind.AppleMusic, "us/playlist/" + applePlaylist)
            && ImportReaders.FromSource("applemusic:us/album/1441164426") == (ImportKind.AppleMusic, "us/album/1441164426")
            && ImportReaders.FromSource("applemusic:us/playlist/../../x") is null && ImportReaders.FromSource("applemusic:us/album/pl.abcdefgh12") is null,
            "an Apple Music playlist can be read again, from a checked address only");

        static string Link(string title) => "{\"title\":\"" + title + "\",\"segue\":{}}";
        static string Lockup(string title, string? artists, string? album, int ms) => "{\"title\":\"" + title + "\",\"duration\":" + ms
            + (artists is null ? "" : ",\"subtitleLinks\":[" + string.Join(",", artists.Split('|').Select(Link)) + "],\"artistName\":\"" + artists.Replace("|", " & ") + "\"")
            + ",\"tertiaryLinks\":" + (album is null ? "null" : "[" + Link(album) + "]") + "}";
        static string ApplePage(string intent, string header, string headerArtist, string tracks, bool more) => "<html><script type=\"application/json\" id=\"serialized-server-data\">"
            + "{\"data\":[{\"intent\":{\"$kind\":\"" + intent + "\"},\"data\":{\"sections\":[{\"itemKind\":\"containerDetailHeaderLockup\",\"items\":[{\"title\":\"" + header + "\",\"subtitleLinks\":[" + Link(headerArtist) + "]}]},"
            + "{\"itemKind\":\"trackLockup\",\"items\":[" + tracks + "]},{\"itemKind\":\"bubbleLockup\",\"items\":[{\"title\":\"Not a song\"}]}]"
            + (more ? ",\"nextIntent\":{\"$kind\":\"PlaylistPaginationIntent\",\"url\":\"/v1/catalog/us/playlists/x/tracks?offset=300\"}" : "") + "}}]}</script></html>";
        var (appleName, appleTracks, appleMore) = ImportReaders.ParseAppleMusic(ApplePage("PlaylistDetailPageIntent", "Today\\u2019s Hits", "Apple Music Hits",
            Lockup("BbY WOW", "KAROL G|Judeline", "NO ME ARREPIENTO", 225835) + "," + Lockup("September", "Earth, Wind & Fire", "The Best of", 215000) + "," + Lockup("", "Nobody", null, 1000), true));
        Check(appleName == "Today’s Hits" && appleMore && appleTracks is [{ Title: "BbY WOW", Artist: "KAROL G", Album: "NO ME ARREPIENTO", DurationMs: 225835 }, { Artist: "Earth, Wind & Fire", Album: "The Best of" }],
            "an Apple Music playlist page gives each song with its first artist (a name with a comma whole), album and length, and says when it holds more");
        var (albumName, albumTracks, albumMore) = ImportReaders.ParseAppleMusic(ApplePage("AlbumDetailPageIntent", "Abbey Road (Remastered)", "The Beatles",
            Lockup("Come Together", null, null, 259947) + "," + Lockup("Something", "The Beatles", null, 182293), false));
        Check(albumName == "Abbey Road (Remastered)" && !albumMore && albumTracks is [{ Title: "Come Together", Artist: "The Beatles", Album: "Abbey Road (Remastered)" }, { Title: "Something", Album: "Abbey Road (Remastered)" }],
            "an Apple Music album page names the album on every song and takes the album's artist where a song names none");
        Reject(() => ImportReaders.ParseAppleMusic("<html>nothing here</html>"), "an Apple Music page without the list says so");
        Reject(() => ImportReaders.ParseAppleMusic("<script type=\"application/json\" id=\"serialized-server-data\">{\"data\":[]}</script>"), "an Apple Music page of another kind says so");

        var musicText = "Name\tArtist\tComposer\tAlbum\tGrouping\tGenre\tSize\tTime\tDisc Number\tYear\tKind\r"
            + "Bohemian Rhapsody\tQueen\tFreddie Mercury\tA Night at the Opera\t\tRock\t8765432\t355\t1\t1975\tApple Music AAC audio file\r"
            + "September\tEarth, Wind & Fire\t\tThe Best of\t\tFunk\t1\t215\t1\t1978\tx\r";
        Check(ImportReaders.Detect(musicText).Kind == ImportKind.Csv
            && ImportReaders.ParseCsv(musicText) is [{ Title: "Bohemian Rhapsody", Artist: "Queen", Album: "A Night at the Opera", DurationMs: 355000 }, { Artist: "Earth, Wind & Fire", DurationMs: 215000 }],
            "the Music app's text export (tabs, lone carriage returns, length in seconds) reads like a CSV");

        const string plist = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple Computer//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0"><dict>
              <key>Major Version</key><integer>1</integer>
              <key>Tracks</key><dict>
                <key>101</key><dict><key>Track ID</key><integer>101</integer><key>Name</key><string>Bohemian Rhapsody</string><key>Artist</key><string>Queen</string><key>Album</key><string>A Night at the Opera</string><key>Total Time</key><integer>354947</integer></dict>
                <key>102</key><dict><key>Track ID</key><integer>102</integer><key>Name</key><string>Hey Jude</string><key>Album Artist</key><string>The Beatles</string></dict>
                <key>103</key><dict><key>Track ID</key><integer>103</integer><key>Name</key><string>No artist</string></dict>
              </dict>
              <key>Playlists</key><array>
                <dict><key>Name</key><string>Library</string><key>Master</key><true/><key>Playlist Items</key><array><dict><key>Track ID</key><integer>101</integer></dict></array></dict>
                <dict><key>Name</key><string>Music</string><key>Distinguished Kind</key><integer>4</integer><key>Playlist Items</key><array><dict><key>Track ID</key><integer>101</integer></dict></array></dict>
                <dict><key>Name</key><string>Road Trip &amp; More</string><key>Playlist Items</key><array><dict><key>Track ID</key><integer>102</integer></dict><dict><key>Track ID</key><integer>103</integer></dict><dict><key>Track ID</key><integer>101</integer></dict><dict><key>Track ID</key><integer>999</integer></dict></array></dict>
                <dict><key>Name</key><string>Old stuff</string><key>Folder</key><true/></dict>
              </array>
            </dict></plist>
            """;
        Check(ImportReaders.ParseExport(plist) is [{ Name: "Road Trip & More", Origin: "the Music app", Source: null, Tracks: [{ Title: "Hey Jude", Artist: "The Beatles" }, { Title: "Bohemian Rhapsody", Artist: "Queen", Album: "A Night at the Opera", DurationMs: 354947 }] }],
            "the Music app's XML export gives its own playlists in order, without the built-in lists, folders or songs it cannot name");
        Reject(() => ImportReaders.ParseExport("<plist><dict><key>Other</key><string>x</string></dict></plist>"), "an XML file that is not a Music app export says what to use");
        Check(Throws(() => ImportReaders.ParseExport("<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///etc/passwd\">]><plist><dict><key>Tracks</key><dict>&e;</dict></dict></plist>")) is System.Xml.XmlException,
            "a Music app export takes no DTD and no outside entities");
        Check(ImportReaders.ParseExport("{\"tracks\":[{\"artist\":\"Queen\",\"track\":\"Bohemian Rhapsody\"}]}") is [{ Name: "Liked Songs", Origin: "Spotify" }], "a JSON export file is still read as Spotify's");

        Check(YtDlp.PlaylistArguments("/deno", "PLabcdefghij12") is var args && args[^1] == "https://www.youtube.com/playlist?list=PLabcdefghij12" && args[^2] == "--"
            && args.Contains("--flat-playlist") && args.Contains("--print") && !args.Contains("--dump-single-json") && !args.Contains("--no-playlist") && args.Contains("--ignore-config") && Throws(() => YtDlp.PlaylistArguments("/deno", "x;rm -rf")) is ProviderException,
            "a YouTube playlist is read flat, from an address built from a checked list id only");

        MusicTrack Song(string title, int ms) => new("1" + ms, title, [new MusicArtistRef("2", "Bonnie Tyler")], "3", null, ms, null, false, null, null);
        var single = new ImportTrack("Total Eclipse of the Heart - Single Edit", "Bonnie Tyler", null, 270_000, null);
        Check(PlaylistImport.Looser(single, [Song("Total Eclipse of the Heart", 420_000), Song("Total Eclipse of the Heart", 300_000)])?.DurationMs == 300_000
            && PlaylistImport.Looser(single, [Song("Total Eclipse of the Heart", 420_000)]) is null && PlaylistImport.Looser(single, [Song("Holding Out for a Hero", 270_000)]) is null,
            "a single edit takes the same song's closest version within a minute, never another song");
        Check(PlaylistImport.Plain("Love of My Life - Remastered 2011") == "Love of My Life" && PlaylistImport.Plain("Stay (feat. Justin Bieber)") == "Stay"
            && PlaylistImport.Plain("(Remix)") == "(Remix)", "a title is searched without its extras, and never searched as nothing");
        MusicTrack Queen(string title, int ms) => new("q" + ms, title, [new MusicArtistRef("4", "Queen")], "5", null, ms, null, false, null, null);
        var legs = new ImportTrack("Death on two Legs", "Queen", null, 223_000, null);
        Check(PlaylistImport.Bare(legs, [Queen("Death On Two Legs (Live, European Tour / 1979)", 300_000), Queen("Death On Two Legs (Dedicated To...)", 223_500)], 3000)?.Title == "Death On Two Legs (Dedicated To...)"
            && PlaylistImport.Bare(legs with { Artist = "Marc Martel" }, [Queen("Death On Two Legs (Dedicated To...)", 223_500)], 3000) is null,
            "a song matches its bracketed catalog title at the same length, and only by the same artist");
        MusicTrack By(string title, string artist, int ms) => new("v" + title.Length + ms, title, [new MusicArtistRef("6", artist)], "7", null, ms, null, false, null, null);
        const string video = "MONEY VERSE RECORDS - KALYANI (with Shreya Ghoshal) MV Money Verse";
        Check(PlaylistImport.InVideo(video, 200_000, [By("Ka", "Shreya Ghoshal", 200_000), By("Kalyani", "Shreya Ghoshal", 205_000), By("Kalyani", "Someone Else", 200_000)])?.Title == "Kalyani"
            && PlaylistImport.InVideo(video, 200_000, [By("Kalyani", "Shreya Ghoshal", 260_000)]) is null
            && PlaylistImport.InVideo(video, null, [By("Kalyan", "Shreya Ghoshal", 200_000)]) is null,
            "a video's song is found when its title and artist both appear as whole words in the video title, at about the same length");
        // Japanese songs: Spotify's title in kana or kanji, the catalog's romanised or translated (from a real "Anime Now" run).
        var shinka = new ImportTrack("シンカ", "Ado", null, 199_726, null);
        Check(PlaylistImport.OtherScript(shinka, [By("Shoka", "Ado", 228_000), By("Shinka (Instrumental)", "Ado", 199_000), By("Shinka", "Ado", 199_000)], both: false)?.Title == "Shinka"
            && PlaylistImport.OtherScript(shinka, [By("Shinka", "Ado", 210_000)], both: true) is null
            && PlaylistImport.OtherScript(shinka, [By("Shinka", "Someone Else", 199_000)], both: true) is null
            && PlaylistImport.OtherScript(shinka with { Title = "シンカ (Instrumental)" }, [By("Shinka (Instrumental)", "Ado", 199_000)], both: false) is not null
            && PlaylistImport.OtherScript(shinka with { DurationMs = null }, [By("Shinka", "Ado", 199_000)], both: true) is null
            && PlaylistImport.OtherScript(new ImportTrack("息", "Nowlu", null, 199_600, null), [By("sukuu", "Nowlu", 199_000), By("Iki", "Nowlu", 199_000)], both: true) is null
            && PlaylistImport.OtherScript(new ImportTrack("星灯", "Kawaguchi Yurina", null, 215_000, null), [By("C.O.S.M.I.C Love", "Kawaguchi Yurina", 216_000), By("Hoshiakari", "Kawaguchi Yurina", 215_000)], both: true)?.Title == "Hoshiakari",
            "a title in another script matches the same artist's song at the same length, not an instrumental, another artist's, or one of two that fit as well");
        var respawn = new ImportTrack("RESPAWN!!", "角巻わため", null, 207_000, null);
        var pulse = new ImportTrack("パルス", "秘めごと", null, 223_400, null);
        Check(PlaylistImport.OtherScript(respawn, [By("RESPAWN!!", "Tsunomaki Watame", 207_000)], both: false) is not null
            && PlaylistImport.OtherScript(respawn, [By("Different Song", "Tsunomaki Watame", 207_000)], both: false) is null
            && PlaylistImport.OtherScript(pulse, [By("Pulse", "HIMEGOTO", 223_000)], both: true) is not null
            && PlaylistImport.OtherScript(pulse, [By("Pulse", "HIMEGOTO", 223_000)], both: false) is null
            && PlaylistImport.OtherScript(new ImportTrack("Pulse", "Himegoto", null, 223_000, null), [By("Other", "Someone", 223_000)], both: true) is null
            && PlaylistImport.OtherScript(new ImportTrack("Ray of Emotion", "TAO", null, 208_100, null), [By("Ray of Emotion", "導凰", 208_000)], both: false) is not null
            && PlaylistImport.OtherScript(new ImportTrack("Hello", "Adele", null, 295_000, null), [By("Hello", "Someone", 295_000), By("Goodbye", "Adele", 295_000)], both: true) is null,
            "an artist in another script needs the same title, and title and artist both in another script only count from the artist-and-title search");
        Check(PlaylistImport.NonLatin("シンカ") && PlaylistImport.NonLatin("ｼﾝｶ") && PlaylistImport.NonLatin("Привет") && PlaylistImport.NonLatin("사랑")
            && !PlaylistImport.NonLatin("Chúng Ta Của Hiện Tại") && !PlaylistImport.NonLatin("ＲＥＳＰＡＷＮ") && !PlaylistImport.NonLatin("Beyoncé") && !PlaylistImport.NonLatin("123 !!"),
            "kana, hangul and Cyrillic are another script; accented, Vietnamese and fullwidth Latin are not");
        var koe = new ImportTrack("声", "yutori", null, 180_200, null);
        Check(PlaylistImport.OtherScript(koe, [By("Koe (声)", "yutori", 180_000)], both: false) is not null
            && PlaylistImport.OtherScript(shinka, [By("Shinka (TV Size)", "Ado", 199_000), By("Shinka - Piano Ver.", "Ado", 199_000), By("Shinka (Live)", "Ado", 199_000)], both: true) is null
            && PlaylistImport.OtherScript(new ImportTrack("Chúng Ta Của Hiện Tại", "Sơn Tùng M-TP", null, 301_000, null), [By("Lạc Trôi", "Sơn Tùng M-TP", 301_000)], both: true) is null
            && PlaylistImport.OtherScript(new ImportTrack("Bohemian Rhapsody", "Queen", null, 354_000, null), [By("Other Song", "Queen", 354_000)], both: true) is null,
            "a catalog title with the original in brackets still counts as romanised; TV size, piano and live versions are passed over; Latin titles never match on length alone");
        Check(MusicCatalog.SameArtist("宮﨑 歩", [new MusicArtistRef("1", "宮﨑歩")]) && MusicCatalog.SameArtist("I.ADORE", [new MusicArtistRef("1", "I.ADORE/R01/Gakuto Uzuki")])
            && !MusicCatalog.SameArtist("AC", [new MusicArtistRef("1", "ACDC")]) && !MusicCatalog.SameArtist("", [new MusicArtistRef("1", "")]),
            "an artist matches spaces aside, or as one of several credited together with slashes");

        Check(ImportReaders.ParseYouTube("Chart\tMONEY VERSE RECORDS - KALYANI (with Shreya Ghoshal) OFFICIAL MUSIC VIDEO | ARJN\tMoney Verse\t200\n").Tracks is [{ Video: "MONEY VERSE RECORDS - KALYANI (with Shreya Ghoshal) Money Verse" }],
            "a YouTube video keeps its whole cleaned title and channel for the last search");
        const string atom = """
            <?xml version="1.0" encoding="UTF-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry><updated>2026-11-21T10:00:00Z</updated><link rel="alternate" type="text/html" href="https://github.com/yt-dlp/yt-dlp/releases/tag/2026.11.21"/></entry>
              <entry><updated>2026-11-10T10:00:00Z</updated><link rel="alternate" type="text/html" href="https://github.com/yt-dlp/yt-dlp/releases/tag/2026.11.10"/></entry>
              <entry><updated>2026-11-15T10:00:00Z</updated><link rel="alternate" type="text/html" href="https://github.com/yt-dlp/yt-dlp/releases/tag/2025.12.30"/></entry>
              <entry><updated>2026-11-16T10:00:00Z</updated><link rel="alternate" type="text/html" href="https://github.com/yt-dlp/yt-dlp/releases/tag/v2027.1.0-rc.1"/></entry>
              <entry><updated>2026-11-01T10:00:00Z</updated><link rel="alternate" type="text/html" href="https://github.com/yt-dlp/yt-dlp/releases/tag/bad%20tag%3B"/></entry>
            </feed>
            """;
        Check(YtDlp.SettledTag(atom, new DateTimeOffset(2026, 11, 22, 0, 0, 0, TimeSpan.Zero) - YtDlp.Settle) == "2026.11.10"
            && YtDlp.SettledTag(atom, new DateTimeOffset(2026, 11, 2, 0, 0, 0, TimeSpan.Zero)) is null
            && Throws(() => YtDlp.SettledTag("<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///etc/passwd\">]><feed>&e;</feed>", DateTimeOffset.UtcNow)) is System.Xml.XmlException,
            "the YouTube tools install the highest settled release (not a later fix to an older line, not a pre-release), never a malformed tag, and the feed takes no DTD");
        Check(YtDlp.Redact("ERROR: unable to open for writing: [Errno 13] Permission denied: '/var/lib/jellyfin/plugins/x/tmp/a.part' see https://example.com/a/b")
                is var redacted && !redacted.Contains("/var/lib", StringComparison.Ordinal) && redacted.Contains("[path]", StringComparison.Ordinal) && redacted.Contains("https://example.com/a/b", StringComparison.Ordinal),
            "yt-dlp errors shown to apps leave out server paths but keep web addresses");
        var root = Path.Combine(Path.GetTempPath(), "streamfin-import-" + Guid.NewGuid().ToString("N"));
        try
        {
            var user = Guid.NewGuid();
            await new MusicLibraryStore(root).UpdateAsync(user, library =>
            {
                library.Playlists.Add(new MusicPlaylist(Guid.NewGuid(), "From Deezer", "", DateTime.UtcNow, DateTime.UtcNow, [], "deezer:908622995"));
                library.Playlists.Add(new MusicPlaylist(Guid.NewGuid(), "Tampered", "", DateTime.UtcNow, DateTime.UtcNow, [], "file:///etc/passwd"));
            }, default);
            var reloaded = await new MusicLibraryStore(root).ReadAsync(user, default);
            Check(reloaded.Playlists is [{ Source: "deezer:908622995" }, { Source: null }], "a playlist keeps where it was imported from, and a source that is not a known kind is dropped");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
