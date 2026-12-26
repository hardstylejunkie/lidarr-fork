using System;
using System.Collections.Generic;
using System.Linq;
using FizzWare.NBuilder;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Cache;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.DecisionEngine.Specifications;
using NzbDrone.Core.DecisionEngine.Specifications.RssSync;
using NzbDrone.Core.DecisionEngine.Specifications.Search;
using NzbDrone.Core.Download.Aggregation;
using NzbDrone.Core.Download.Aggregation.Aggregators;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.ParserTests.ParsingServiceTests
{
    // Release names that credit more than one artist. Real database, title parser, fuzzy matching and decision rules:
    // mocks hid that a shortened artist went on to match albums loosely.
    [TestFixture]
    public class JoinedCreditFixture : DbTest
    {
        private ParsingService _parser;
        private DownloadDecisionMaker _decisions;
        private int _profileId;

        [SetUp]
        public void Setup()
        {
            var profile = new QualityProfile
            {
                Name = "Test",
                Items = Qualities.QualityFixture.GetDefaultQualities(Quality.FLAC),
                Cutoff = Quality.FLAC.Id
            };
            Mocker.Resolve<QualityProfileRepository>().Insert(profile);
            _profileId = profile.Id;

            var artists = new ArtistService(Mocker.Resolve<ArtistRepository>(), null, null, new CacheManager(), TestLogger);
            var albums = new AlbumService(Mocker.Resolve<AlbumRepository>(), null, null, TestLogger);
            _parser = new ParsingService(null, artists, albums, null, TestLogger);

            var formats = new Mock<ICustomFormatCalculationService>();
            formats.Setup(c => c.ParseCustomFormat(It.IsAny<RemoteAlbum>(), It.IsAny<long>())).Returns(new List<CustomFormat>());

            var specs = new IDecisionEngineSpecification[]
            {
                new MonitoredAlbumSpecification(TestLogger),
                new ArtistSpecification(TestLogger),
                new AlbumRequestedSpecification(TestLogger),
                new SingleAlbumSearchMatchSpecification(TestLogger)
            };

            _decisions = new DownloadDecisionMaker(specs, _parser, formats.Object, new RemoteAlbumAggregationService(Array.Empty<IAggregateRemoteAlbum>(), TestLogger), TestLogger);
        }

        private Artist GivenArtist(string name)
        {
            var metadata = Builder<ArtistMetadata>.CreateNew().BuildNew();
            metadata.Name = name;
            metadata.ForeignArtistId = Guid.NewGuid().ToString();
            metadata.Aliases = new List<string>();
            Mocker.Resolve<ArtistMetadataRepository>().Insert(metadata);

            var artist = Builder<Artist>.CreateNew().BuildNew();
            artist.Metadata = metadata;
            artist.ArtistMetadataId = metadata.Id;
            artist.Name = name;
            artist.CleanName = name.CleanArtistName();
            artist.Monitored = true;
            artist.QualityProfileId = _profileId;
            artist.Path = "/music/" + name;
            Mocker.Resolve<ArtistRepository>().Insert(artist);

            return artist;
        }

        private Album GivenAlbum(Artist artist, string title, string type = "Single")
        {
            var album = new Album
            {
                ForeignAlbumId = Guid.NewGuid().ToString(),
                Artist = artist,
                ArtistMetadataId = artist.ArtistMetadataId,
                Title = title,
                CleanTitle = title.CleanArtistName(),
                Monitored = true,
                AlbumType = type
            };
            Mocker.Resolve<AlbumRepository>().Insert(album);

            return album;
        }

        private Album GivenUptownFunk()
        {
            var ronson = GivenArtist("Mark Ronson");
            GivenArtist("Bruno Mars");
            GivenAlbum(ronson, "Stop Me");
            GivenAlbum(ronson, "Ooh Wee");
            GivenAlbum(ronson, "Late Night Feelings", "Album");

            return GivenAlbum(ronson, "Uptown Funk!");
        }

        private DownloadDecision Rss(string title)
        {
            return _decisions.GetRssDecision(new List<ReleaseInfo> { new ReleaseInfo { Title = title, Indexer = "Test" } }).Single();
        }

        private DownloadDecision Search(Album album, string title)
        {
            var criteria = new AlbumSearchCriteria
            {
                Artist = album.Artist.Value,
                Albums = new List<Album> { album },
                AlbumTitle = album.Title
            };

            return _decisions.GetSearchDecision(new List<ReleaseInfo> { new ReleaseInfo { Title = title, Indexer = "Test" } }, criteria).Single();
        }

        private static void ShouldBe(DownloadDecision decision, Album album)
        {
            decision.Rejections.Should().BeEmpty();
            decision.RemoteAlbum.Artist.Id.Should().Be(album.Artist.Value.Id);
            decision.RemoteAlbum.Albums.Should().ContainSingle(a => a.Id == album.Id);
        }

        [TestCase("Mark.Ronson.feat.Bruno.Mars-Uptown.Funk-WEB-FLAC-2014-TEST")]
        [TestCase("Mark.Ronson.Feat..Bruno.Mars-Uptown.Funk-WEB-FLAC-2014-TEST")]
        [TestCase("Mark_Ronson_Feat._Bruno_Mars-Uptown_Funk-CDS-FLAC-2014-TEST")]
        [TestCase("Mark Ronson ft. Bruno Mars - Uptown Funk (2014) [WEB FLAC]")]
        [TestCase("Mark Ronson & Bruno Mars - Uptown Funk (2014) FLAC")]
        [TestCase("Mark_Ronson_and_Bruno_Mars-Uptown_Funk-WEB-FLAC-2014-TEST")]
        [TestCase("Mark Ronson, Bruno Mars - Uptown Funk (2014) FLAC")]
        [TestCase("Mark Ronson x Bruno Mars - Uptown Funk (2014) FLAC")]
        [TestCase("Mark.Ronson-Uptown.Funk.feat.Bruno.Mars-WEB-FLAC-2014-TEST")]
        [TestCase("Mark_Ronson-Uptown_Funk_(feat._Bruno_Mars)-WEB-FLAC-2014-TEST")]
        public void should_match_a_joint_release_to_its_first_artist(string title)
        {
            var album = GivenUptownFunk();

            ShouldBe(Rss(title), album);
            ShouldBe(Search(album, title), album);
        }

        [TestCase("Uptown Funk", "Extended", "Mark.Ronson.Feat..Bruno.Mars-Uptown.Funk-Extended-WEB-FLAC-2014-TEST")]
        [TestCase("Uptown Funk", "Live", "Mark Ronson feat. Bruno Mars - Uptown Funk (Live) (2014) FLAC")]
        [TestCase("Uptown Funk", "Live", "Mark.Ronson.feat.Bruno.Mars.Uptown.Funk.(Live).2014.WEB.FLAC.24-bit.44.1kHz-StellarRift")]
        [TestCase("Uptown Funk", "Remixes", "Mark.Ronson.feat.Bruno.Mars.Uptown.Funk.Remixes.2014.WEB.FLAC.24-bit.44.1kHz-StellarRift")]
        [TestCase("Uptown Funk", "Remixes", "Mark.Ronson.Feat..Bruno.Mars-Uptown.Funk-Remixes-WEB-FLAC-2014-TEST")]
        [TestCase("One", "Remixes", "Mark.Ronson.Feat..Bruno.Mars-One-Remixes-WEB-FLAC-2014-DRONE")]
        [TestCase("One", "Remixes", "Mark.Ronson.Feat..Bruno.Mars-One-Remixes-WEB-FLAC-2014-TEST")]
        [TestCase("Love", "Live", "Mark Ronson feat. Bruno Mars - Love (Live at Love Parade) (2014) FLAC")]
        [TestCase("Uptown Funk", "feat. DaBaby", "Mark.Ronson.Feat..Bruno.Mars-Uptown.Funk.feat.DaBaby-WEB-FLAC-2014-TEST")]
        public void should_not_take_another_version_for_the_searched_album(string basic, string suffix, string title)
        {
            var artist = GivenArtist("Mark Ronson");
            var main = GivenAlbum(artist, basic);
            GivenAlbum(artist, basic + (suffix.StartsWith("feat.") ? " " + suffix : " (" + suffix + ")"));
            var parsed = Parser.Parser.ParseAlbumTitle(title);
            var rss = _decisions.GetRssDecision(new List<ReleaseInfo> { new ReleaseInfo { Title = title, Indexer = "Test" } }).SingleOrDefault();
            var search = Search(main, title);
            TestContext.WriteLine($"CASE {title} raw={parsed?.AlbumTitle ?? "<null>"} RSS={rss?.RemoteAlbum?.Albums?.FirstOrDefault()?.Id} search={search.RemoteAlbum.Albums.FirstOrDefault()?.Id} rejected={search.Rejections.Count()}");
            search.Rejections.Should().NotBeEmpty();
        }

        [TestCase("Mark.Ronson.Feat..Bruno.Mars-Uptown.Funk-WEB-FLAC-2014-TEST")]
        [TestCase("Mark.Ronson.feat.Bruno.Mars.Uptown.Funk.2014.WEB.FLAC.24-bit.44.1kHz-StellarRift")]
        public void should_accept_the_plain_title_in_a_search(string title)
        {
            var main = GivenAlbum(GivenArtist("Mark Ronson"), "Uptown Funk");
            Search(main, title).Rejections.Should().BeEmpty();
        }

        [TestCase("GloRilla.feat.Sexyy.Red.Jiggly.Bow.Bow.2026.WEB.FLAC.24-bit.44.1kHz-StellarRift", true)]
        [TestCase("GloRilla.feat.Sexyy.Red.Jiggly.Bow.Bow.(Live).2026.WEB.FLAC.24-bit.44.1kHz-StellarRift", false)]
        [TestCase("GloRilla.feat.Sexyy.Red.Jiggly.Bow.Bow.Remixes.2026.WEB.FLAC.24-bit.44.1kHz-StellarRift", false)]
        [TestCase("GloRilla feat. Sexyy Red - Jiggly Bow Bow (Live) (2026) FLAC", false)]
        public void should_respect_the_version_in_an_artist_search(string title, bool original)
        {
            var artist = GivenArtist("GloRilla");
            var album = GivenAlbum(artist, "Jiggly Bow Bow");
            var criteria = new ArtistSearchCriteria
            {
                Artist = artist,
                Albums = new List<Album> { album, GivenAlbum(artist, "Unrelated Release") }
            };
            var reports = new List<ReleaseInfo> { new ReleaseInfo { Title = title, Indexer = "Test" } };
            var result = _decisions.GetSearchDecision(reports, criteria).SingleOrDefault();
            var accepted = result != null && !result.Rejections.Any() && result.RemoteAlbum.Albums.Any(a => a.Id == album.Id);
            TestContext.WriteLine($"CASE artist {title} raw={Parser.Parser.ParseAlbumTitle(title)?.AlbumTitle ?? "<null>"} accepted as original={accepted}");
            accepted.Should().Be(original);
        }

        [Test]
        public void should_keep_the_release_name_and_find_the_album_again()
        {
            const string title = "Mark.Ronson-Uptown.Funk.feat.Bruno.Mars-WEB-FLAC-2014-TEST";
            var album = GivenUptownFunk();
            var remoteAlbum = Rss(title).RemoteAlbum;

            // Delayed and manual grabs look the album up again from the parsed title
            remoteAlbum.ParsedAlbumInfo.ReleaseTitle.Should().Be(title);
            _parser.GetAlbums(remoteAlbum.ParsedAlbumInfo, remoteAlbum.Artist).Should().ContainSingle(a => a.Id == album.Id);
        }

        [TestCase("Mark Ronson feat. Bruno Mars - Uptown Funk Remixes (2014) FLAC")]
        [TestCase("Mark.Ronson.feat.Bruno.Mars-Uptown.Funk-Remixes-WEB-FLAC-2014-TEST")]
        [TestCase("Mark.Ronson.Feat..Bruno.Mars-Uptown.Funk.(Remixes)-WEB-2015-TEST")]
        [TestCase("Mark Ronson feat. Bruno Mars - Uptown Funk (Live) (2014) FLAC")]
        [TestCase("Mark_Ronson_feat._Bruno_Mars-Uptown_Funk_(Trinidad_James_Remix)-WEB-FLAC-2015-TEST")]
        [TestCase("Mark Ronson feat. Bruno Mars - Uptown Funk (Instrumental) (2014) FLAC")]
        [TestCase("Mark Ronson feat. Bruno Mars - Stop Me If You Can (2014) FLAC")]
        [TestCase("Mark Ronson feat. Bruno Mars - Stop (2014) FLAC")]
        public void should_not_match_another_version_or_a_similar_title(string title)
        {
            GivenUptownFunk();

            Rss(title).RemoteAlbum.Albums.Should().BeEmpty();
        }

        [TestCase("Mark Ronson feat. Bruno Mars - Uptown Funk (Extended) (2014) FLAC")]
        [TestCase("Mark Ronson feat. Bruno Mars - Uptown Funk (Remastered) (2014) FLAC")]
        [TestCase("Mark Ronson feat. Bruno Mars - Uptown Funk (Deluxe Edition) (2014) FLAC")]
        [TestCase("Mark Ronson feat. Bruno Mars - Uptown Funk (Sped Up) (2014) FLAC")]
        [TestCase("Mark.Ronson.Feat..Bruno.Mars-Uptown.Funk-Extended-WEB-FLAC-2014-TEST")]
        [TestCase("Mark.Ronson.Feat..Bruno.Mars-Uptown.Funk-Anniversary-WEB-FLAC-2014-TEST")]
        public void should_not_match_an_edition_to_the_original(string title)
        {
            var original = GivenUptownFunk();
            GivenAlbum(original.Artist.Value, "Uptown Funk! (Something Else)");

            Rss(title).RemoteAlbum.Albums.Should().BeEmpty();
        }

        [TestCase("Mark.Ronson.Feat..Bruno.Mars-Uptown.Funk-Extended-WEB-FLAC-2014-TEST")]
        [TestCase("Mark Ronson feat. Bruno Mars - Uptown Funk (Extended) (2014) FLAC")]
        [TestCase("Mark.Ronson-Uptown.Funk.feat.Bruno.Mars-Extended-WEB-FLAC-2014-TEST")]
        public void should_match_an_edition_by_its_full_title(string title)
        {
            var extended = GivenAlbum(GivenUptownFunk().Artist.Value, "Uptown Funk! (Extended)");

            ShouldBe(Rss(title), extended);
        }

        [TestCase("Mark_Ronson_feat._Bruno_Mars-Uptown_Funk-(88843095002)-CDM-FLAC-2014-TEST")]
        [TestCase("Mark_Ronson_feat._Bruno_Mars-Uptown_Funk-SINGLE-16BIT-WEB-FLAC-2014-TEST")]
        [TestCase("Mark Ronson feat. Bruno Mars - Uptown Funk (Original Mix) (2014) [WEB FLAC 24bit-44.1kHz]")]
        [TestCase("Mark_Ronson_feat._Bruno_Mars-Uptown_Funk-PROPER-Retail-2CD-FLAC-2014-LiVE")]
        public void should_understand_the_usual_words_of_a_release_name(string title)
        {
            var album = GivenUptownFunk();

            ShouldBe(Rss(title), album);
        }

        [Test]
        public void should_not_mistake_a_word_of_the_title_for_a_version()
        {
            var ronson = GivenArtist("Mark Ronson");
            var original = GivenAlbum(ronson, "Live Forever");
            var live = GivenAlbum(ronson, "Live Forever (Live)");

            ShouldBe(Rss("Mark Ronson feat. Bruno Mars - Live Forever (2014) FLAC"), original);
            ShouldBe(Rss("Mark Ronson feat. Bruno Mars - Live Forever (Live) (2014) FLAC"), live);
        }

        [TestCase("Dua.Lipa-Levitating.feat.DaBaby-WEB-FLAC-2020-TEST")]
        [TestCase("Dua Lipa - Levitating feat. DaBaby (2020) FLAC")]
        public void should_not_cut_down_the_title_of_another_known_release(string title)
        {
            var lipa = GivenArtist("Dua Lipa");
            var original = GivenAlbum(lipa, "Levitating");
            var featured = GivenAlbum(lipa, "Levitating feat. DaBaby");

            ShouldBe(Rss(title), featured);
            ShouldBe(Search(featured, title), featured);
            Search(original, title).Rejections.Should().NotBeEmpty();
        }

        [TestCase("Mark.Ronson.Feat..Bruno.Mars-Uptown.Funk-Remixes-WEB-FLAC-2014-TEST")]
        [TestCase("Mark Ronson feat. Bruno Mars - Uptown Funk (Live) (2014) FLAC")]
        public void should_not_accept_another_version_in_a_search(string title)
        {
            Search(GivenUptownFunk(), title).Rejections.Should().NotBeEmpty();
        }

        [TestCase("MercyMe.Welcome.to.the.New.(Deluxe.Version).2014.WEB.FLAC.24-bit.88.2kHz-StellarRift")]
        [TestCase("MercyMe.Welcome.to.the.New.(Bonus.Track.Version).2014.WEB.FLAC.24-bit.88.2kHz-StellarRift")]
        public void should_still_accept_an_edition_of_the_album_in_a_search(string title)
        {
            var album = GivenAlbum(GivenArtist("MercyMe"), "Welcome to the New", "Album");

            ShouldBe(Search(album, title), album);
        }

        // names of real grabs: the title was found in the group, inside a word, or in a longer title
        [TestCase("Ed Sheeran", "Perfect", "Ed.Sheeran-X-Deluxe.Edition-CD-FLAC-2014-PERFECT")]
        [TestCase("Ed Sheeran", "Sing", "Ed_Sheeran_And_Martin_Garrix_-_Repeat_It-(STMPD932A)-SINGLE-WEB-2026-iDC")]
        [TestCase("Metallica", "S&M", "Metallica-S&M2 2020 WEB 24bit-48kHz FLAC-R&H")]
        [TestCase("Disturbed", "Disturbed", "Disturbed.Disturbed.-.Live.at.Red.Rocks.2010.WEB.FLAC.24-bit.48kHz-StellarRift")]
        public void should_not_find_the_title_in_something_else(string artist, string album, string title)
        {
            Search(GivenAlbum(GivenArtist(artist), album), title).Rejections.Should().NotBeEmpty();
        }

        [TestCase("Mark Ronson", "One", "Mark.Ronson.feat.One.Direction.One.2014.WEB.FLAC.24-bit.44.1kHz-StellarRift")]
        [TestCase("Mark Ronson", "Uptown Funk", "Mark.Ronson.feat.Bruno.Mars.Uptown.Funk.2014.WEB.FLAC.24-bit.44.1kHz-LiVE")]
        [TestCase("Styx", "Mr. Roboto", "Styx.feat.Someone.Mr..Roboto.Edited.Version.1983.WEB.FLAC.24-bit.44.1kHz-StellarRift")]
        public void should_still_find_the_title_in_a_search(string artist, string album, string title)
        {
            var wanted = GivenAlbum(GivenArtist(artist), album);

            ShouldBe(Search(wanted, title), wanted);
        }

        [TestCase("YOASOBI 夜に駆けるEP 2019", "夜に駆ける", false)]
        [TestCase("Artist One FLAC 2014", "One", false)]
        [TestCase("Artist One Extended 2014", "One", true)]
        [TestCase("Artist One Extended Edition 2014", "One", false)]
        [TestCase("Artist One Extended Play 2014", "One", false)]
        [TestCase("Artist One Live", "One", true)]
        [TestCase("Artist Someone 2014", "One", true)]
        public void should_tell_another_version_from_the_album(string release, string title, bool another)
        {
            var group = release.EndsWith("Live") ? "Live" : null;

            _parser.NamesAnotherVersion(new RemoteAlbum
            {
                ParsedAlbumInfo = new ParsedAlbumInfo { ReleaseTitle = release, ArtistName = release.Split(' ')[0], AlbumTitle = title, ReleaseGroup = group },
                Albums = new List<Album> { new Album() }
            }).Should().Be(another);
        }

        [Test]
        public void should_accept_a_guest_whose_name_looks_like_a_version()
        {
            var album = GivenAlbum(GivenArtist("Cheat Codes"), "Only You");
            GivenAlbum(album.Artist.Value, "No Promises");

            ShouldBe(Search(album, "Cheat_Codes-Only_You_feat._Little_Mix-WEB-FLAC-2018-TEST"), album);
        }

        [TestCase("Dua.Lipa-Levitating.feat.DaBaby-Remixes-WEB-FLAC-2020-TEST")]
        [TestCase("Dua Lipa - Levitating feat. DaBaby (Live) (2020) FLAC")]
        public void should_not_take_the_original_when_its_remix_is_known_too(string title)
        {
            var lipa = GivenArtist("Dua Lipa");
            var original = GivenAlbum(lipa, "Levitating");
            GivenAlbum(lipa, "Levitating (Remix)");

            Rss(title).RemoteAlbum.Albums.Should().NotContain(a => a.Id == original.Id);
        }

        [Test]
        public void should_match_a_version_that_is_a_release_of_its_own()
        {
            var ronson = GivenUptownFunk().Artist.Value;
            var remixes = GivenAlbum(ronson, "Uptown Funk! (remixes)");

            ShouldBe(Rss("Mark Ronson feat. Bruno Mars - Uptown Funk Remixes (2015) FLAC"), remixes);
        }

        [Test]
        public void should_not_mistake_a_name_for_a_version()
        {
            var live = GivenArtist("Live");
            var album = GivenAlbum(live, "Lightning Crashes");
            GivenAlbum(live, "Selling the Drama");

            ShouldBe(Rss("Live feat. Someone - Lightning Crashes (1994) FLAC"), album);
        }

        [TestCase("Levitating (Remix)", "Single")]
        [TestCase("Levitating", "Album")]
        public void should_find_the_searched_album_beside_a_similar_one(string otherTitle, string otherType)
        {
            var lipa = GivenArtist("Dua Lipa");
            var album = GivenAlbum(lipa, "Levitating");
            GivenAlbum(lipa, otherTitle, otherType);

            ShouldBe(Search(album, "Dua.Lipa-Levitating.feat.DaBaby-WEB-FLAC-2020-TEST"), album);
        }

        [Test]
        public void should_not_choose_between_two_releases_with_the_same_title()
        {
            var ronson = GivenUptownFunk().Artist.Value;
            GivenAlbum(ronson, "Uptown Funk!", "Album");

            Rss("Mark Ronson feat. Bruno Mars - Uptown Funk (2014) FLAC").RemoteAlbum.Albums.Should().BeEmpty();
        }

        [Test]
        public void should_not_match_the_guest()
        {
            GivenAlbum(GivenArtist("Bruno Mars"), "Uptown Funk!");

            Rss("Mark Ronson feat. Bruno Mars - Uptown Funk (2014) FLAC").RemoteAlbum.Artist.Should().BeNull();
        }

        [Test]
        public void should_prefer_the_whole_name()
        {
            GivenAlbum(GivenArtist("Simon"), "Bookends");
            var duo = GivenArtist("Simon & Garfunkel");

            // The duo has no such album: that is no reason to fall back to Simon's
            Rss("Simon & Garfunkel feat. Someone - Bookends (1968) FLAC").RemoteAlbum.Artist.Should().BeNull();

            var album = GivenAlbum(duo, "Bookends");
            ShouldBe(Rss("Simon & Garfunkel - Bookends (1968) FLAC"), album);
            ShouldBe(Rss("Simon & Garfunkel feat. Someone - Bookends (1968) FLAC"), album);
        }

        [Test]
        public void should_keep_an_x_that_belongs_to_the_name()
        {
            const string title = "Lil Nas X feat. Billy Ray Cyrus - Old Town Road (2019) FLAC";
            var album = GivenAlbum(GivenArtist("Lil Nas X"), "Old Town Road");
            GivenAlbum(GivenArtist("Lil Nas"), "Old Town Road");

            ShouldBe(Rss(title), album);
            ShouldBe(Search(album, title), album);
        }

        [Test]
        public void should_not_split_inside_a_word()
        {
            GivenAlbum(GivenArtist("Alex"), "Overcome");

            Rss("Alexandra Burke - Overcome (2009) FLAC").RemoteAlbum.Artist.Should().BeNull();
        }

        [Test]
        public void should_not_match_a_discography()
        {
            GivenAlbum(GivenArtist("Simon"), "Greatest Hits");

            Rss("Simon & Garfunkel - Discography (1964-2010) FLAC").RemoteAlbum.Artist.Should().BeNull();
        }

        [Test]
        public void should_confirm_the_import_artist_by_the_album()
        {
            GivenAlbum(GivenArtist("Earth"), "Earth 2");
            var ronson = GivenUptownFunk().Artist.Value;

            _parser.GetArtist("Mark Ronson feat. Bruno Mars - Uptown Funk (2014) FLAC").Id.Should().Be(ronson.Id);
            _parser.GetArtist("Mark Ronson feat. Bruno Mars - Something Else (2014) FLAC").Should().BeNull();
            _parser.GetArtist("Earth, Wind & Fire - September (1978) FLAC").Should().BeNull();
        }
    }
}
