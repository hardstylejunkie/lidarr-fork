using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using FizzWare.NBuilder;
using FizzWare.NBuilder.PropertyNaming;
using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Core.MediaFiles.TrackImport.Identification;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Test.Common;

namespace NzbDrone.Core.Test.MediaFiles.TrackImport.Identification
{
    // we need to use random strings to test the va (so we don't just get artist1, artist2 etc which are too similar)
    // but the standard random value namer would give paths that are too long on windows
    public class RandomValueNamerShortStrings : RandomValuePropertyNamer
    {
        private static readonly List<char> AllowedChars;
        private readonly IRandomGenerator _generator;

        public RandomValueNamerShortStrings(BuilderSettings settings)
            : base(settings)
        {
            _generator = new RandomGenerator();
        }

        static RandomValueNamerShortStrings()
        {
            AllowedChars = new List<char>();
            for (var c = 'a'; c < 'z'; c++)
            {
                AllowedChars.Add(c);
            }

            for (var c = 'A'; c < 'Z'; c++)
            {
                AllowedChars.Add(c);
            }

            for (var c = '0'; c < '9'; c++)
            {
                AllowedChars.Add(c);
            }
        }

        protected override string GetString(MemberInfo memberInfo)
        {
            var length = _generator.Next(1, 100);

            var chars = new char[length];

            for (var i = 0; i < length; i++)
            {
                var index = _generator.Next(0, AllowedChars.Count - 1);
                chars[i] = AllowedChars[index];
            }

            var bytes = Encoding.UTF8.GetBytes(chars);
            return Encoding.UTF8.GetString(bytes, 0, bytes.Length);
        }
    }

    [TestFixture]
    public class TrackGroupingServiceFixture : CoreTest<TrackGroupingService>
    {
        private List<LocalTrack> GivenTracks(string root, string artist, string album, int count)
        {
            var fileInfos = Builder<ParsedTrackInfo>
                .CreateListOfSize(count)
                .All()
                .With(f => f.ArtistTitle = artist)
                .With(f => f.AlbumTitle = album)
                .With(f => f.AlbumMBId = null)
                .With(f => f.ReleaseMBId = null)
                .Build();

            var tracks = fileInfos.Select(x => Builder<LocalTrack>
                                          .CreateNew()
                                          .With(y => y.FileTrackInfo = x)
                                          .With(y => y.Path = Path.Combine(root, x.Title))
                                          .Build()).ToList();

            return tracks;
        }

        private List<LocalTrack> GivenTracksWithNoTags(string root, int count)
        {
            var outp = new List<LocalTrack>();

            for (var i = 0; i < count; i++)
            {
                var track = Builder<LocalTrack>
                    .CreateNew()
                    .With(y => y.FileTrackInfo = new ParsedTrackInfo())
                    .With(y => y.Path = Path.Combine(root, $"{i}.mp3"))
                    .Build();
                outp.Add(track);
            }

            return outp;
        }

        [Repeat(100)]
        private List<LocalTrack> GivenVaTracks(string root, string album, int count)
        {
            var settings = new BuilderSettings();
            settings.SetPropertyNamerFor<ParsedTrackInfo>(new RandomValueNamerShortStrings(settings));

            var builder = new Builder(settings);

            var fileInfos = builder
                .CreateListOfSize<ParsedTrackInfo>(count)
                .All()
                .With(f => f.AlbumTitle = "album")
                .With(f => f.AlbumMBId = null)
                .With(f => f.ReleaseMBId = null)
                .Build();

            var tracks = fileInfos.Select(x => Builder<LocalTrack>
                                          .CreateNew()
                                          .With(y => y.FileTrackInfo = x)
                                          .With(y => y.Path = Path.Combine(@"C:\music\incoming".AsOsAgnostic(), x.Title))
                                          .Build()).ToList();

            return tracks;
        }

        [TestCase(1)]
        [TestCase(2)]
        [TestCase(10)]
        public void single_artist_is_not_various_artists(int count)
        {
            var tracks = GivenTracks(@"C:\music\incoming".AsOsAgnostic(), "artist", "album", count);
            TrackGroupingService.IsVariousArtists(tracks).Should().Be(false);
        }

        // GivenVaTracks uses random names so repeat multiple times to try to prompt any intermittent failures
        [Test]
        [Repeat(100)]
        public void all_different_artists_is_various_artists()
        {
            var tracks = GivenVaTracks(@"C:\music\incoming".AsOsAgnostic(), "album", 10);
            TrackGroupingService.IsVariousArtists(tracks).Should().Be(true);
        }

        [Test]
        public void two_artists_is_not_various_artists()
        {
            var dir = @"C:\music\incoming".AsOsAgnostic();
            var tracks = GivenTracks(dir, "artist1", "album", 10);
            tracks.AddRange(GivenTracks(dir, "artist2", "album", 10));

            TrackGroupingService.IsVariousArtists(tracks).Should().Be(false);
        }

        [Test]
        [Repeat(100)]
        public void mostly_different_artists_is_various_artists()
        {
            var dir = @"C:\music\incoming".AsOsAgnostic();
            var tracks = GivenVaTracks(dir, "album", 10);
            tracks.AddRange(GivenTracks(dir, "single_artist", "album", 2));
            TrackGroupingService.IsVariousArtists(tracks).Should().Be(true);
        }

        [TestCase("")]
        [TestCase("Various Artists")]
        [TestCase("Various")]
        [TestCase("VA")]
        [TestCase("Unknown")]
        public void va_artist_title_is_various_artists(string artist)
        {
            var tracks = GivenTracks(@"C:\music\incoming".AsOsAgnostic(), artist, "album", 10);
            TrackGroupingService.IsVariousArtists(tracks).Should().Be(true);
        }

        [TestCase("Va?!")]
        [TestCase("Va Va Voom")]
        [TestCase("V.A. Jr.")]
        [TestCase("Ca Va")]
        public void va_in_artist_name_is_not_various_artists(string artist)
        {
            var tracks = GivenTracks(@"C:\music\incoming".AsOsAgnostic(), artist, "album", 10);
            TrackGroupingService.IsVariousArtists(tracks).Should().Be(false);
        }

        [TestCase(1)]
        [TestCase(2)]
        [TestCase(10)]
        public void should_group_single_artist_album(int count)
        {
            var tracks = GivenTracks(@"C:\music\incoming".AsOsAgnostic(), "artist", "album", count);
            var output = Subject.GroupTracks(tracks);

            TrackGroupingService.IsVariousArtists(tracks).Should().Be(false);
            TrackGroupingService.LooksLikeSingleRelease(tracks).Should().Be(true);

            output.Count.Should().Be(1);
            output[0].LocalTracks.Count.Should().Be(count);
        }

        [TestCase("cd")]
        [TestCase("disc")]
        [TestCase("disk")]
        public void should_group_multi_disc_release(string mediaName)
        {
            var tracks = GivenTracks($"C:\\music\\incoming\\artist - album\\{mediaName} 1".AsOsAgnostic(), "artist", "album", 10);
            tracks.AddRange(GivenTracks($"C:\\music\\incoming\\artist - album\\{mediaName} 2".AsOsAgnostic(), "artist", "album", 5));

            TrackGroupingService.IsVariousArtists(tracks).Should().Be(false);
            TrackGroupingService.LooksLikeSingleRelease(tracks).Should().Be(true);

            var output = Subject.GroupTracks(tracks);
            output.Count.Should().Be(1);
            output[0].LocalTracks.Count.Should().Be(15);
        }

        [Test]
        public void should_not_group_two_different_albums_by_same_artist()
        {
            var tracks = GivenTracks($"C:\\music\\incoming\\artist - album1".AsOsAgnostic(), "artist", "album1", 10);
            tracks.AddRange(GivenTracks($"C:\\music\\incoming\\artist - album2".AsOsAgnostic(), "artist", "album2", 5));

            TrackGroupingService.IsVariousArtists(tracks).Should().Be(false);
            TrackGroupingService.LooksLikeSingleRelease(tracks).Should().Be(false);

            var output = Subject.GroupTracks(tracks);
            output.Count.Should().Be(2);
            output[0].LocalTracks.Count.Should().Be(10);
            output[1].LocalTracks.Count.Should().Be(5);
        }

        [Test]
        public void should_group_albums_with_typos()
        {
            var tracks = GivenTracks($"C:\\music\\incoming\\artist - album".AsOsAgnostic(), "artist", "Rastaman Vibration (Remastered)", 10);
            tracks.AddRange(GivenTracks($"C:\\music\\incoming\\artist - album".AsOsAgnostic(), "artist", "Rastaman Vibration (Remastered", 5));

            TrackGroupingService.IsVariousArtists(tracks).Should().Be(false);
            TrackGroupingService.LooksLikeSingleRelease(tracks).Should().Be(true);

            var output = Subject.GroupTracks(tracks);
            output.Count.Should().Be(1);
            output[0].LocalTracks.Count.Should().Be(15);
        }

        [Test]
        public void should_not_group_two_different_tracks_in_same_directory()
        {
            var tracks = GivenTracks($"C:\\music\\incoming".AsOsAgnostic(), "artist", "album1", 1);
            tracks.AddRange(GivenTracks($"C:\\music\\incoming".AsOsAgnostic(), "artist", "album2", 1));

            TrackGroupingService.IsVariousArtists(tracks).Should().Be(false);
            TrackGroupingService.LooksLikeSingleRelease(tracks).Should().Be(false);

            var output = Subject.GroupTracks(tracks);
            output.Count.Should().Be(2);
            output[0].LocalTracks.Count.Should().Be(1);
            output[1].LocalTracks.Count.Should().Be(1);
        }

        [Test]
        public void should_separate_two_albums_in_same_directory()
        {
            var tracks = GivenTracks($"C:\\music\\incoming\\artist discog".AsOsAgnostic(), "artist", "album1", 10);
            tracks.AddRange(GivenTracks($"C:\\music\\incoming\\artist disog".AsOsAgnostic(), "artist", "album2", 5));

            TrackGroupingService.IsVariousArtists(tracks).Should().Be(false);
            TrackGroupingService.LooksLikeSingleRelease(tracks).Should().Be(false);

            var output = Subject.GroupTracks(tracks);
            output.Count.Should().Be(2);
            output[0].LocalTracks.Count.Should().Be(10);
            output[1].LocalTracks.Count.Should().Be(5);
        }

        [Test]
        public void should_separate_many_albums_in_same_directory()
        {
            var tracks = new List<LocalTrack>();
            for (var i = 0; i < 100; i++)
            {
                tracks.AddRange(GivenTracks($"C:\\music".AsOsAgnostic(), "artist" + i, "album" + i, 10));
            }

            // don't test various artists here because it's designed to only work if there's a common album
            TrackGroupingService.LooksLikeSingleRelease(tracks).Should().Be(false);

            var output = Subject.GroupTracks(tracks);
            output.Count.Should().Be(100);
            output.Select(x => x.LocalTracks.Count).Distinct().Should().BeEquivalentTo(new List<int> { 10 });
        }

        [Test]
        public void should_group_the_same_way_in_any_order()
        {
            var results = new List<string>();

            for (var turn = 0; turn < 6; turn++)
            {
                var files = GivenTracks(@"C:\Music\incoming".AsOsAgnostic(), "Example", "Greatest Hits", 6);
                var ids = new[] { ("a", "ra"), ("b", "rb"), (null, "rb"), (null, null), ("a", null), ("b", null) };

                for (var i = 0; i < ids.Length; i++)
                {
                    files[i].FileTrackInfo.AlbumMBId = ids[i].Item1;
                    files[i].FileTrackInfo.ReleaseMBId = ids[i].Item2;
                    files[i].FileTrackInfo.ArtistTitle = i == 3 ? "Example feat. Guest" : "Example";
                    files[i].Path = $"{i}";
                }

                var groups = Subject.GroupTracks(files.Skip(turn).Concat(files.Take(turn)).ToList());
                results.Add(string.Join(" | ", groups.Select(x => string.Join(",", x.LocalTracks.Select(t => t.Path).OrderBy(t => t))).OrderBy(x => x)));
            }

            results.Distinct().Should().ContainSingle();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void should_keep_a_release_together_when_one_album_id_is_missing(bool reverse)
        {
            var files = GivenTracks(@"C:\Music\incoming".AsOsAgnostic(), "Example", "Greatest Hits", 3);
            files[0].FileTrackInfo.AlbumMBId = "bbc45e2b-6916-42a0-87d6-5ee2c8c2e155";
            files[1].FileTrackInfo.AlbumMBId = "5aa59aa2-597e-41ce-8469-b6436dcffa18";
            files[0].FileTrackInfo.ReleaseMBId = "178bfcf2-0142-46ef-99d0-9c063500750e";
            files[1].FileTrackInfo.ReleaseMBId = files[2].FileTrackInfo.ReleaseMBId = "035f1998-da24-4cc1-8567-2d5058a5711f";
            if (reverse)
            {
                files.Reverse();
            }

            var result = Subject.GroupTracks(files);
            TestContext.WriteLine($"CASE reverse {reverse}, groups {string.Join(",", result.Select(x => x.LocalTracks.Count))}");
            result.Should().HaveCount(2);
            result.Select(x => x.LocalTracks.Count).Should().BeEquivalentTo(1, 2);
        }

        [Test]
        public void should_not_merge_albums_with_different_musicbrainz_ids()
        {
            var root = @"C:\music\incoming".AsOsAgnostic();
            var solo = GivenTracks(root, "Simon", "Greatest Hits", 4);
            var duo = GivenTracks(root, "Simon & Garfunkel", "Greatest Hits", 5);
            foreach (var t in solo)
            {
                t.FileTrackInfo.AlbumMBId = "bbc45e2b-6916-42a0-87d6-5ee2c8c2e155";
            }

            foreach (var t in duo)
            {
                t.FileTrackInfo.AlbumMBId = "5aa59aa2-597e-41ce-8469-b6436dcffa18";
            }

            solo.AddRange(duo);
            TrackGroupingService.LooksLikeSingleRelease(solo).Should().BeFalse();
            Subject.GroupTracks(solo).Should().HaveCount(2);
        }

        [Test]
        public void should_separate_two_albums_by_different_artists_in_same_directory()
        {
            var tracks = GivenTracks($"C:\\music\\incoming".AsOsAgnostic(), "artist1", "album1", 10);
            tracks.AddRange(GivenTracks($"C:\\music\\incoming".AsOsAgnostic(), "artist2", "album2", 5));

            TrackGroupingService.IsVariousArtists(tracks).Should().Be(false);
            TrackGroupingService.LooksLikeSingleRelease(tracks).Should().Be(false);

            var output = Subject.GroupTracks(tracks);
            output.Count.Should().Be(2);
            output[0].LocalTracks.Count.Should().Be(10);
            output[1].LocalTracks.Count.Should().Be(5);
        }

        [Test]
        [Repeat(100)]
        public void should_group_va_release()
        {
            var tracks = GivenVaTracks(@"C:\music\incoming".AsOsAgnostic(), "album", 10);

            TrackGroupingService.IsVariousArtists(tracks).Should().Be(true);
            TrackGroupingService.LooksLikeSingleRelease(tracks).Should().Be(true);

            var output = Subject.GroupTracks(tracks);
            output.Count.Should().Be(1);
            output[0].LocalTracks.Count.Should().Be(10);
        }

        private List<LocalTrack> GivenTracksWithArtists(string root, string album, params string[] artists)
        {
            var tracks = new List<LocalTrack>();

            for (var i = 0; i < artists.Length; i++)
            {
                var fileInfo = Builder<ParsedTrackInfo>
                    .CreateNew()
                    .With(f => f.ArtistTitle = artists[i])
                    .With(f => f.AlbumTitle = album)
                    .With(f => f.Title = $"track{i}")
                    .With(f => f.AlbumMBId = null)
                    .With(f => f.ReleaseMBId = null)
                    .Build();

                tracks.Add(Builder<LocalTrack>
                    .CreateNew()
                    .With(y => y.FileTrackInfo = fileInfo)
                    .With(y => y.Path = Path.Combine(root, $"{i:00}.mp3"))
                    .Build());
            }

            return tracks;
        }

        [Test]
        public void should_group_album_with_featured_artist_credits()
        {
            var dir = @"C:\music\incoming\Asher Roth - RetroHash".AsOsAgnostic();
            var tracks = GivenTracksWithArtists(dir,
                                                "RetroHash",
                                                "Asher Roth feat. ZZ Ward",
                                                "Asher Roth feat. Curren$y",
                                                "Asher Roth",
                                                "Asher Roth",
                                                "Asher Roth feat. Coyle Girelli",
                                                "Asher Roth feat. Vic Mensa",
                                                "Asher Roth feat. Major Myjah",
                                                "Asher Roth feat. Major Myjah",
                                                "Asher Roth",
                                                "Asher Roth feat. Chuck Inglish");

            TrackGroupingService.IsVariousArtists(tracks).Should().Be(false);
            TrackGroupingService.LooksLikeSingleRelease(tracks).Should().Be(true);

            var output = Subject.GroupTracks(tracks);
            output.Count.Should().Be(1);
            output[0].LocalTracks.Count.Should().Be(10);
        }

        [Test]
        public void should_group_album_with_comma_separated_collaborators()
        {
            var dir = @"C:\music\incoming\Mumford & Sons - Prizefighter".AsOsAgnostic();
            var artists = Enumerable.Repeat("Mumford & Sons", 10)
                .Concat(new[] { "Mumford & Sons, Chris Stapleton", "Mumford & Sons, Gracie Abrams", "Mumford & Sons, Gigi Perez", "Mumford & Sons, Hozier" })
                .ToArray();
            var tracks = GivenTracksWithArtists(dir, "Prizefighter", artists);

            TrackGroupingService.IsVariousArtists(tracks).Should().Be(false);
            TrackGroupingService.LooksLikeSingleRelease(tracks).Should().Be(true);

            var output = Subject.GroupTracks(tracks);
            output.Count.Should().Be(1);
            output[0].LocalTracks.Count.Should().Be(14);
        }

        [Test]
        public void should_group_album_where_every_track_has_a_different_featured_artist()
        {
            var dir = @"C:\music\incoming\album".AsOsAgnostic();
            var tracks = GivenTracksWithArtists(dir,
                                                "album",
                                                "Tech N9ne feat. Krizz Kaliko",
                                                "Tech N9ne feat. Big Scoob",
                                                "Tech N9ne feat. Kutt Calhoun",
                                                "Tech N9ne feat. Stevie Stone",
                                                "Tech N9ne feat. Ces Cru");

            TrackGroupingService.IsVariousArtists(tracks).Should().Be(false);
            TrackGroupingService.LooksLikeSingleRelease(tracks).Should().Be(true);

            var output = Subject.GroupTracks(tracks);
            output.Count.Should().Be(1);
            output[0].LocalTracks.Count.Should().Be(5);
        }

        [Test]
        public void should_still_detect_various_artists_when_tracks_carry_featured_credits()
        {
            var dir = @"C:\music\incoming\compilation".AsOsAgnostic();
            var headliners = new[] { "Adele", "Beyoncé", "Coldplay", "Drake", "Eminem", "Foo Fighters", "Gorillaz", "Hozier", "Interpol", "Jamiroquai" };
            var artists = headliners.Select((x, i) => $"{x} feat. Guest{i}").ToArray();
            var tracks = GivenTracksWithArtists(dir, "compilation", artists);

            TrackGroupingService.IsVariousArtists(tracks).Should().Be(true);
        }

        [TestCase("Asher Roth feat. ZZ Ward", "Asher Roth", true)]
        [TestCase("Asher Roth featuring ZZ Ward", "asher roth", true)]
        [TestCase("Mumford & Sons, Chris Stapleton", "Mumford & Sons", true)]
        [TestCase("Lil Nas X (feat. Jack Harlow)", "Lil Nas X", true)]
        [TestCase("Lil Nas X x Jack Harlow", "Lil Nas X", true)]
        [TestCase("Silverstein ft. Cassadee Pope", "Silverstein", true)]
        [TestCase("Jay-Z", "Jay", false)]
        [TestCase("Mumford & Sons Tribute Band", "Mumford & Sons", false)]
        [TestCase("Asher Roth", "Asher Roth", false)]
        [TestCase("Asher Roth", "Asher Roth feat. ZZ Ward", false)]
        [TestCase("", "Asher Roth", false)]
        [TestCase("Asher Roth feat. ZZ Ward", null, false)]
        public void should_recognise_collaboration_credits(string value, string primary, bool expected)
        {
            TrackGroupingService.IsCollaborationOf(value, primary).Should().Be(expected);
        }

        [TestCase("Asher Roth feat. ZZ Ward", "Asher Roth")]
        [TestCase("Mumford & Sons, Chris Stapleton", "Mumford")]
        [TestCase("Mumford & Sons", "Mumford")]
        [TestCase("Crosby, Stills & Nash", "Crosby")]
        [TestCase("Lil Nas X", "Lil Nas X")]
        [TestCase("Lil Nas X (feat. Jack Harlow)", "Lil Nas X")]
        [TestCase("Florence + the Machine", "Florence")]
        [TestCase("(hed) p.e.", "(hed) p.e.")]
        [TestCase("", "")]
        [TestCase(null, null)]
        public void should_reduce_credit_to_a_grouping_key(string value, string expected)
        {
            TrackGroupingService.CollaborationKey(value).Should().Be(expected);
        }

        [Test]
        public void should_not_group_two_albums_by_different_artists_with_same_title()
        {
            var tracks = GivenTracks($"C:\\music\\incoming\\album".AsOsAgnostic(), "artist1", "album", 10);
            tracks.AddRange(GivenTracks($"C:\\music\\incoming\\album".AsOsAgnostic(), "artist2", "album", 5));

            TrackGroupingService.IsVariousArtists(tracks).Should().Be(false);
            TrackGroupingService.LooksLikeSingleRelease(tracks).Should().Be(false);

            var output = Subject.GroupTracks(tracks);

            output.Count.Should().Be(2);
            output[0].LocalTracks.Count.Should().Be(10);
            output[1].LocalTracks.Count.Should().Be(5);
        }

        [Test]
        public void should_not_fail_if_all_tags_null()
        {
            var tracks = GivenTracksWithNoTags($"C:\\music\\incoming\\album".AsOsAgnostic(), 10);

            TrackGroupingService.IsVariousArtists(tracks).Should().Be(false);
            TrackGroupingService.LooksLikeSingleRelease(tracks).Should().Be(true);

            var output = Subject.GroupTracks(tracks);
            output.Count.Should().Be(1);
            output[0].LocalTracks.Count.Should().Be(10);
        }

        [Test]
        public void should_not_fail_if_some_tags_null()
        {
            var tracks = GivenTracks($"C:\\music\\incoming\\album".AsOsAgnostic(), "artist1", "album", 10);
            tracks.AddRange(GivenTracksWithNoTags($"C:\\music\\incoming\\album".AsOsAgnostic(), 2));

            TrackGroupingService.IsVariousArtists(tracks).Should().Be(false);
            TrackGroupingService.LooksLikeSingleRelease(tracks).Should().Be(true);

            var output = Subject.GroupTracks(tracks);
            output.Count.Should().Be(1);
            output[0].LocalTracks.Count.Should().Be(12);
        }

        [Test]
        public void should_cope_with_one_album_in_subfolder_of_another()
        {
            var tracks = GivenTracks($"C:\\music\\incoming\\album".AsOsAgnostic(), "artist1", "album", 10);
            tracks.AddRange(GivenTracks($"C:\\music\\incoming\\album\\anotheralbum".AsOsAgnostic(), "artist2", "album2", 10));

            TrackGroupingService.IsVariousArtists(tracks).Should().Be(false);
            TrackGroupingService.LooksLikeSingleRelease(tracks).Should().Be(false);

            var output = Subject.GroupTracks(tracks);

            foreach (var group in output)
            {
                TestLogger.Debug($"*** group {group} ***");
                TestLogger.Debug(string.Join("\n", group.LocalTracks.Select(x => x.Path)));
            }

            output.Count.Should().Be(2);
            output[0].LocalTracks.Count.Should().Be(10);
            output[1].LocalTracks.Count.Should().Be(10);
        }
    }
}
