using System.Collections.Generic;
using System.Linq;
using FizzWare.NBuilder;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.ParserTests.ParsingServiceTests
{
    [TestFixture]
    public class GetAlbumsFixture : CoreTest<ParsingService>
    {
        [Test]
        public void should_not_fail_if_search_criteria_contains_multiple_albums_with_the_same_name()
        {
            var artist = Builder<Artist>.CreateNew().Build();
            var albums = Builder<Album>.CreateListOfSize(2).All().With(x => x.Title = "IdenticalTitle").Build().ToList();
            var criteria = new AlbumSearchCriteria
            {
                Artist = artist,
                Albums = albums
            };

            var parsed = new ParsedAlbumInfo
            {
                AlbumTitle = "IdenticalTitle"
            };

            Subject.GetAlbums(parsed, artist, criteria).Should().BeEquivalentTo(new List<Album>());

            Mocker.GetMock<IAlbumService>()
                .Verify(s => s.FindAllByTitle(artist.ArtistMetadataId, "IdenticalTitle"), Times.Once());
        }

        [Test]
        public void should_match_search_criteria_album_when_title_case_differs()
        {
            var artist = Builder<Artist>.CreateNew().Build();
            var album = Builder<Album>.CreateNew()
                .With(x => x.Title = "Here and Now")
                .With(x => x.CleanTitle = "Here and Now".CleanArtistName())
                .Build();

            var criteria = new AlbumSearchCriteria
            {
                Artist = artist,
                Albums = new List<Album> { album }
            };

            var parsed = new ParsedAlbumInfo
            {
                AlbumTitle = "Here And Now"
            };

            Subject.GetAlbums(parsed, artist, criteria).Should().BeEquivalentTo(new List<Album> { album });

            Mocker.GetMock<IAlbumService>()
                .Verify(s => s.FindAllByTitle(It.IsAny<int>(), It.IsAny<string>()), Times.Never());
        }

        [Test]
        public void should_prefer_album_type_when_multiple_albums_share_a_title()
        {
            var artist = Builder<Artist>.CreateNew().Build();
            var single = Builder<Album>.CreateNew()
                .With(x => x.Id = 1)
                .With(x => x.Title = "Here and Now")
                .With(x => x.AlbumType = "Single")
                .Build();
            var album = Builder<Album>.CreateNew()
                .With(x => x.Id = 2)
                .With(x => x.Title = "Here and Now")
                .With(x => x.AlbumType = "Album")
                .Build();

            Mocker.GetMock<IAlbumService>()
                .Setup(s => s.FindAllByTitle(artist.ArtistMetadataId, "Here And Now"))
                .Returns(new List<Album> { single, album });

            var parsed = new ParsedAlbumInfo
            {
                AlbumTitle = "Here And Now"
            };

            Subject.GetAlbums(parsed, artist).Should().BeEquivalentTo(new List<Album> { album });
        }

        [Test]
        public void should_not_map_when_multiple_albums_of_the_same_type_share_a_title()
        {
            var artist = Builder<Artist>.CreateNew().Build();
            var albums = Builder<Album>.CreateListOfSize(2)
                .All()
                .With(x => x.Title = "IdenticalTitle")
                .With(x => x.AlbumType = "Album")
                .Build()
                .ToList();

            Mocker.GetMock<IAlbumService>()
                .Setup(s => s.FindAllByTitle(artist.ArtistMetadataId, "IdenticalTitle"))
                .Returns(albums);

            var parsed = new ParsedAlbumInfo
            {
                AlbumTitle = "IdenticalTitle"
            };

            Subject.GetAlbums(parsed, artist).Should().BeEquivalentTo(new List<Album>());
        }
    }
}
