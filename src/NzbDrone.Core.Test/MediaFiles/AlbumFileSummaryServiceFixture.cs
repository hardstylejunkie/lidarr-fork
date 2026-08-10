using System.Collections.Generic;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Music;
using NzbDrone.Core.Profiles;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.MediaFiles
{
    [TestFixture]
    public class AlbumFileSummaryServiceFixture : CoreTest<AlbumFileSummaryService>
    {
        private Artist _artist;
        private CustomFormat _formatA;
        private CustomFormat _formatB;

        [SetUp]
        public void Setup()
        {
            _formatA = new CustomFormat("Format A") { Id = 1 };
            _formatB = new CustomFormat("Format B") { Id = 2 };

            var profile = new QualityProfile
            {
                Id = 1,
                Cutoff = Quality.FLAC.Id,
                FormatItems = new List<ProfileFormatItem>
                {
                    new ProfileFormatItem { Format = _formatA, Score = 10 },
                    new ProfileFormatItem { Format = _formatB, Score = -5 }
                }
            };

            _artist = new Artist
            {
                Id = 5,
                Name = "2Pac",
                QualityProfile = new LazyLoaded<QualityProfile>(profile)
            };

            Mocker.GetMock<ICustomFormatService>()
                  .Setup(s => s.All())
                  .Returns(new List<CustomFormat> { _formatA, _formatB });
        }

        private TrackFile GivenFile(int albumId, QualityModel quality, string releaseGroup, params CustomFormat[] formats)
        {
            var file = new TrackFile
            {
                Id = (albumId * 100) + 1,
                AlbumId = albumId,
                Path = $"/music/2Pac/2Pac - Album {albumId} (2012) [CD][FLAC]-WRE/0{albumId} - track.flac",
                Quality = quality,
                ReleaseGroup = releaseGroup
            };

            Mocker.GetMock<ICustomFormatCalculationService>()
                  .Setup(s => s.ParseCustomFormat(file, _artist, It.IsAny<List<CustomFormat>>()))
                  .Returns(new List<CustomFormat>(formats));

            return file;
        }

        private void GivenFiles(params TrackFile[] files)
        {
            Mocker.GetMock<IMediaFileService>()
                  .Setup(s => s.GetFilesByArtist(_artist.Id))
                  .Returns(new List<TrackFile>(files));
        }

        [Test]
        public void should_surface_weakest_quality_and_minimum_score()
        {
            GivenFiles(
                GivenFile(1, new QualityModel(Quality.FLAC), "WRE", _formatA),
                GivenFile(1, new QualityModel(Quality.MP3_320), "WRE", _formatB));

            var summary = Subject.GetSummariesByArtist(_artist)[1];

            summary.Quality.Quality.Should().Be(Quality.MP3_320);
            summary.CustomFormatScore.Should().Be(-5);
        }

        [Test]
        public void should_union_formats_across_files()
        {
            GivenFiles(
                GivenFile(1, new QualityModel(Quality.FLAC), "WRE", _formatA),
                GivenFile(1, new QualityModel(Quality.FLAC), "WRE", _formatA, _formatB));

            var summary = Subject.GetSummariesByArtist(_artist)[1];

            summary.CustomFormats.Should().BeEquivalentTo(new List<CustomFormat> { _formatA, _formatB });
        }

        [Test]
        public void should_use_most_common_release_group_with_folder_fallback()
        {
            // two files carry a stored group, one resolves via the album folder (-WRE)
            GivenFiles(
                GivenFile(1, new QualityModel(Quality.FLAC), "STORED"),
                GivenFile(1, new QualityModel(Quality.FLAC), "STORED"),
                GivenFile(1, new QualityModel(Quality.FLAC), null));

            var summary = Subject.GetSummariesByArtist(_artist)[1];

            summary.ReleaseGroup.Should().Be("STORED");
        }

        [Test]
        public void should_resolve_release_group_from_folder_when_none_stored()
        {
            GivenFiles(GivenFile(1, new QualityModel(Quality.FLAC), null));

            var summary = Subject.GetSummariesByArtist(_artist)[1];

            summary.ReleaseGroup.Should().Be("WRE");
        }

        [Test]
        public void should_group_summaries_by_album()
        {
            GivenFiles(
                GivenFile(1, new QualityModel(Quality.FLAC), "WRE", _formatA),
                GivenFile(2, new QualityModel(Quality.MP3_320), "WRE", _formatB));

            var summaries = Subject.GetSummariesByArtist(_artist);

            summaries.Should().HaveCount(2);
            summaries[1].CustomFormatScore.Should().Be(10);
            summaries[2].CustomFormatScore.Should().Be(-5);
        }

        [Test]
        public void should_return_empty_for_artist_without_files()
        {
            GivenFiles();

            Subject.GetSummariesByArtist(_artist).Should().BeEmpty();
        }
    }
}
