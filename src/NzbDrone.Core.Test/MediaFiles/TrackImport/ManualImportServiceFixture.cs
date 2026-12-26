using System.Collections.Generic;
using System.IO.Abstractions;
using System.Linq;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.TrackedDownloads;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.TrackImport;
using NzbDrone.Core.MediaFiles.TrackImport.Manual;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.RootFolders;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Test.Common;

namespace NzbDrone.Core.Test.MediaFiles.TrackImport
{
    [TestFixture]
    public class ManualImportServiceFixture : CoreTest<ManualImportService>
    {
        private List<ImportDecision<LocalTrack>> _decisions;

        [SetUp]
        public void Setup()
        {
            var artist = new Artist { Id = 1, Path = @"C:\Music\Disturbed".AsOsAgnostic() };

            Mocker.GetMock<IArtistService>().Setup(x => x.GetArtist(1)).Returns(artist);
            Mocker.GetMock<IAlbumService>().Setup(x => x.GetAlbum(2)).Returns(new Album { Id = 2 });
            Mocker.GetMock<IReleaseService>().Setup(x => x.GetRelease(3)).Returns(new AlbumRelease { Id = 3 });
            Mocker.GetMock<ITrackService>().Setup(x => x.GetTracks(It.IsAny<IEnumerable<int>>())).Returns(new List<Track> { new Track { Id = 4 } });
            Mocker.GetMock<IDiskProvider>().Setup(x => x.GetFileInfo(It.IsAny<string>())).Returns(Mock.Of<IFileInfo>());
            Mocker.GetMock<IRootFolderService>().Setup(x => x.GetBestRootFolder(It.IsAny<string>())).Returns(new RootFolder());

            Mocker.GetMock<IImportApprovedTracks>()
                .Setup(x => x.Import(It.IsAny<List<ImportDecision<LocalTrack>>>(), It.IsAny<bool>(), It.IsAny<DownloadClientItem>(), It.IsAny<ImportMode>()))
                .Callback<List<ImportDecision<LocalTrack>>, bool, DownloadClientItem, ImportMode>((decisions, replace, item, mode) => _decisions = decisions)
                .Returns(new List<ImportResult>());
        }

        private string ImportedReleaseGroup(string path, string downloadId = null, string releaseGroup = null)
        {
            Subject.Execute(new ManualImportCommand
            {
                Files = new List<ManualImportFile>
                {
                    new ()
                    {
                        Path = path.AsOsAgnostic(),
                        ArtistId = 1,
                        AlbumId = 2,
                        AlbumReleaseId = 3,
                        TrackIds = new List<int> { 4 },
                        DownloadId = downloadId,
                        ReleaseGroup = releaseGroup
                    }
                },
                ImportMode = ImportMode.Copy
            });

            return _decisions.Single().Item.ReleaseGroup;
        }

        [TestCase("OBZEN")]
        [TestCase(null)]
        public void should_keep_the_group_of_a_library_file_in_the_preview(string saved)
        {
            var path = @"C:\Music\Disturbed\Disturbed - The Sickness (2000) [CD][FLAC]-Other\Disturbed - The Sickness - 13 - God of the Mind.flac".AsOsAgnostic();
            var track = new LocalTrack
            {
                Path = path,
                Artist = new Artist { Id = 1, Path = @"C:\Music\Disturbed".AsOsAgnostic() },
                Tracks = new List<Track>()
            };

            Mocker.GetMock<IMediaFileService>().Setup(x => x.GetFileWithPath(path)).Returns(new TrackFile { ReleaseGroup = saved });
            Mocker.GetMock<IDiskProvider>().Setup(x => x.FileExists(path)).Returns(true);
            Mocker.GetMock<IMakeImportDecision>().Setup(x => x.GetImportDecisions(It.IsAny<List<IFileInfo>>(), null, null, It.IsAny<ImportDecisionMakerConfig>()))
                .Returns(new List<ImportDecision<LocalTrack>> { new ImportDecision<LocalTrack>(track) });
            var preview = Subject.GetMediaFiles(path, null, null, FilterFilesType.None, false).Single().ReleaseGroup;
            var persisted = ImportedReleaseGroup(path, releaseGroup: preview);
            TestContext.WriteLine($"CASE existing group {saved ?? "<null>"} preview {preview} resubmitted {persisted}");
            persisted.Should().Be(saved);
        }

        [TestCase(true, null)]
        [TestCase(false, "Other")]
        public void should_not_fill_the_group_of_a_library_file_when_the_preview_is_updated(bool libraryFile, string expected)
        {
            var path = @"C:\Music\Disturbed\The Sickness-Other\13.flac".AsOsAgnostic();
            var track = new LocalTrack { Path = path, ReleaseGroup = "Other", Tracks = new List<Track>() };

            Mocker.GetMock<IMediaFileService>().Setup(x => x.GetFileWithPath(path)).Returns(libraryFile ? new TrackFile() : null);
            Mocker.GetMock<IMakeImportDecision>().Setup(x => x.GetImportDecisions(It.IsAny<List<IFileInfo>>(), It.IsAny<IdentificationOverrides>(), null, It.IsAny<ImportDecisionMakerConfig>()))
                .Returns(new List<ImportDecision<LocalTrack>> { new ImportDecision<LocalTrack>(track) });

            Subject.UpdateItems(new List<ManualImportItem> { new ManualImportItem { Path = path } }).Single().ReleaseGroup.Should().Be(expected);
        }

        [Test]
        public void should_show_the_release_group_in_the_preview()
        {
            var path = @"C:\downloads\renamed\song.flac".AsOsAgnostic();
            var track = new LocalTrack { Path = path, ReleaseGroup = "FoundGroup", Tracks = new List<Track>() };
            Mocker.GetMock<IDiskProvider>().Setup(x => x.FileExists(path)).Returns(true);
            Mocker.GetMock<IMakeImportDecision>().Setup(x => x.GetImportDecisions(It.IsAny<List<IFileInfo>>(), null, null, It.IsAny<ImportDecisionMakerConfig>()))
                .Returns(new List<ImportDecision<LocalTrack>> { new ImportDecision<LocalTrack>(track) });
            Subject.GetMediaFiles(path, null, null, FilterFilesType.None, false).Single().ReleaseGroup.Should().Be(track.ReleaseGroup);
        }

        [Test]
        public void should_not_take_the_release_group_of_an_unrelated_folder_above()
        {
            ImportedReleaseGroup(@"C:\downloads\Someone_Else-Not_This_Album-WEB-FLAC-2001-NOTMINE\Disturbed - The Sickness (2000)\01. Voices.flac").Should().BeNull();
        }

        [Test]
        public void should_use_release_group_sent_with_the_file()
        {
            ImportedReleaseGroup(@"C:\downloads\Disturbed.The.Sickness.2000.WEB.FLAC.16-bit.44.1kHz-StellarRift\01. Voices.flac", releaseGroup: "Chosen")
                .Should().Be("Chosen");
        }

        [Test]
        public void should_parse_release_group_from_tracked_download_title()
        {
            Mocker.GetMock<ITrackedDownloadService>()
                .Setup(x => x.Find("hash"))
                .Returns(new TrackedDownload { DownloadItem = new DownloadClientItem { Title = "Disturbed.The.Sickness.2000.WEB.FLAC.24-bit.192kHz-StellarRift" } });

            ImportedReleaseGroup(@"C:\downloads\renamed\01. Voices.flac", downloadId: "hash")
                .Should().Be("StellarRift");
        }

        [Test]
        public void should_parse_release_group_from_download_folder()
        {
            ImportedReleaseGroup(@"C:\downloads\Disturbed.The.Sickness.2000.WEB.FLAC.24-bit.192kHz-StellarRift\01. Voices.flac")
                .Should().Be("StellarRift");
        }

        [Test]
        public void should_parse_release_group_from_download_folder_above_disc_folder()
        {
            ImportedReleaseGroup(@"C:\downloads\Disturbed-The_Sickness-2CD-FLAC-2000-GRP\CD1\101-voices.flac")
                .Should().Be("GRP");
        }

        [Test]
        public void should_keep_release_group_of_existing_library_file()
        {
            Mocker.GetMock<IMediaFileService>()
                .Setup(x => x.GetFileWithPath(It.IsAny<string>()))
                .Returns(new TrackFile { ReleaseGroup = "OBZEN" });

            ImportedReleaseGroup(@"C:\Music\Disturbed\Disturbed - The Sickness (2000) [CD][FLAC]-Other\Disturbed - The Sickness - 13 - God of the Mind.flac")
                .Should().Be("OBZEN");
        }

        [Test]
        public void should_not_parse_library_folder_of_existing_file()
        {
            ImportedReleaseGroup(@"C:\Music\Disturbed\Disturbed - The Sickness (2000) [CD][FLAC]-Other\Disturbed - The Sickness - 13 - God of the Mind.flac")
                .Should().BeNull();
        }
    }
}
