using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Core.MediaFiles.TrackImport.Aggregation.Aggregators;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.MediaFiles.TrackImport.Aggregation.Aggregators
{
    [TestFixture]
    public class AggregateReleaseGroupFixture : CoreTest<AggregateReleaseGroup>
    {
        [Test]
        public void should_prefer_download_client_album_info()
        {
            var localTrack = new LocalTrack
            {
                DownloadClientAlbumInfo = new ParsedAlbumInfo { ReleaseGroup = "ENRiCH" },
                DownloadClientReleaseGroup = "Other",
                FolderAlbumInfo = new ParsedAlbumInfo { ReleaseGroup = "Folder" }
            };

            Subject.Aggregate(localTrack, false).ReleaseGroup.Should().Be("ENRiCH");
        }

        [Test]
        public void should_use_folder_info_before_download_client_title_group()
        {
            var localTrack = new LocalTrack
            {
                DownloadClientReleaseGroup = "Other",
                FolderAlbumInfo = new ParsedAlbumInfo { ReleaseGroup = "Folder" }
            };

            Subject.Aggregate(localTrack, false).ReleaseGroup.Should().Be("Folder");
        }

        [Test]
        public void should_fall_back_to_download_client_title_group_when_title_did_not_parse()
        {
            var localTrack = new LocalTrack
            {
                DownloadClientReleaseGroup = "StellarRift",
                FileTrackInfo = new ParsedTrackInfo()
            };

            Subject.Aggregate(localTrack, false).ReleaseGroup.Should().Be("StellarRift");
        }

        [Test]
        public void should_leave_release_group_empty_when_nothing_has_one()
        {
            var localTrack = new LocalTrack
            {
                FileTrackInfo = new ParsedTrackInfo()
            };

            Subject.Aggregate(localTrack, false).ReleaseGroup.Should().BeNull();
        }
    }
}
