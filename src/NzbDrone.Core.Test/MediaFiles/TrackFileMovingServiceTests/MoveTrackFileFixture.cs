using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FizzWare.NBuilder;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.Download;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Music;
using NzbDrone.Core.Organizer;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.RootFolders;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Test.Common;

namespace NzbDrone.Core.Test.MediaFiles.TrackFileMovingServiceTests
{
    [TestFixture]
    public class MoveTrackFileFixture : CoreTest<TrackFileMovingService>
    {
        private Artist _artist;
        private TrackFile _trackFile;
        private LocalTrack _localtrack;

        [SetUp]
        public void Setup()
        {
            _artist = Builder<Artist>.CreateNew()
                                     .With(s => s.Path = @"C:\Test\Music\Artist".AsOsAgnostic())
                                     .Build();

            _trackFile = Builder<TrackFile>.CreateNew()
                                               .With(f => f.Path = null)
                                               .With(f => f.Path = Path.Combine(_artist.Path, @"Album\File.mp3"))
                                               .Build();

            _localtrack = Builder<LocalTrack>.CreateNew()
                                                 .With(l => l.Artist = _artist)
                                                 .With(l => l.Tracks = Builder<Track>.CreateListOfSize(1).Build().ToList())
                                                 .Build();

            Mocker.GetMock<IBuildFileNames>()
                .Setup(s => s.BuildTrackFilePath(It.IsAny<List<Track>>(), It.IsAny<Artist>(), It.IsAny<Album>(), It.IsAny<TrackFile>(), It.IsAny<string>(), It.IsAny<NamingConfig>(), It.IsAny<List<CustomFormat>>()))
                .Returns(@"C:\Test\Music\Artist\Album\File Name.mp3".AsOsAgnostic());

            var rootFolder = @"C:\Test\Music\".AsOsAgnostic();

            Mocker.GetMock<IRootFolderService>()
                .Setup(s => s.GetBestRootFolder(It.IsAny<string>()))
                .Returns(new RootFolder { Path = rootFolder });

            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.FolderExists(rootFolder))
                  .Returns(true);

            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.FileExists(It.IsAny<string>()))
                  .Returns(true);
        }

        [Test]
        public void should_catch_UnauthorizedAccessException_during_folder_inheritance()
        {
            WindowsOnly();

            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.InheritFolderPermissions(It.IsAny<string>()))
                  .Throws<UnauthorizedAccessException>();

            Subject.MoveTrackFile(_trackFile, _localtrack);
        }

        [Test]
        public void should_catch_InvalidOperationException_during_folder_inheritance()
        {
            WindowsOnly();

            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.InheritFolderPermissions(It.IsAny<string>()))
                  .Throws<InvalidOperationException>();

            Subject.MoveTrackFile(_trackFile, _localtrack);
        }

        [Test]
        public void should_notify_on_artist_folder_creation()
        {
            Subject.MoveTrackFile(_trackFile, _localtrack);

            Mocker.GetMock<IEventAggregator>()
                  .Verify(s => s.PublishEvent<TrackFolderCreatedEvent>(It.Is<TrackFolderCreatedEvent>(p =>
                      p.ArtistFolder.IsNotNullOrWhiteSpace())), Times.Once());
        }

        [Test]
        public void should_notify_on_album_folder_creation()
        {
            Subject.MoveTrackFile(_trackFile, _localtrack);

            Mocker.GetMock<IEventAggregator>()
                  .Verify(s => s.PublishEvent<TrackFolderCreatedEvent>(It.Is<TrackFolderCreatedEvent>(p =>
                      p.AlbumFolder.IsNotNullOrWhiteSpace())), Times.Once());
        }

        [Test]
        public void should_not_notify_if_artist_folder_already_exists()
        {
            Mocker.GetMock<IDiskProvider>()
                  .Setup(s => s.FolderExists(_artist.Path))
                  .Returns(true);

            Subject.MoveTrackFile(_trackFile, _localtrack);

            Mocker.GetMock<IEventAggregator>()
                  .Verify(s => s.PublishEvent<TrackFolderCreatedEvent>(It.Is<TrackFolderCreatedEvent>(p =>
                      p.ArtistFolder.IsNotNullOrWhiteSpace())), Times.Never());
        }

        private string GivenComputedPath(params string[] parts)
        {
            var path = Path.Combine(new[] { _artist.Path }.Concat(parts).ToArray());

            Mocker.GetMock<IBuildFileNames>()
                .Setup(s => s.BuildTrackFilePath(It.IsAny<List<Track>>(), It.IsAny<Artist>(), It.IsAny<Album>(), It.IsAny<TrackFile>(), It.IsAny<string>(), It.IsAny<NamingConfig>(), It.IsAny<List<CustomFormat>>()))
                .Returns(path);

            Mocker.GetMock<IImportScript>()
                .Setup(s => s.TryImport(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<LocalTrack>(), It.IsAny<TrackFile>(), It.IsAny<TransferMode>(), It.IsAny<DownloadClientItem>()))
                .Returns(ScriptImportDecision.DeferMove);

            return path;
        }

        [Test]
        public void should_move_into_the_folder_the_album_keeps()
        {
            GivenComputedPath("Album [WEB][FLAC 16bit]", "CD 02", "File Name.mp3");
            var expected = Path.Combine(_artist.Path, "Album [WEB][FLAC 24bit]", "File Name.mp3");
            Mocker.GetMock<IDiskProvider>().Setup(s => s.FileExists(expected)).Returns(false);
            _localtrack.KeptAlbumFolder = new AlbumFolder { Name = "Album [WEB][FLAC 24bit]", Flat = true };
            var source = _trackFile.Path;

            Subject.MoveTrackFile(_trackFile, _localtrack);

            Mocker.GetMock<IDiskTransferService>()
                .Verify(v => v.TransferFile(source, expected, TransferMode.Move, false), Times.Once());
            _trackFile.Path.Should().Be(expected);
        }

        [Test]
        public void should_keep_the_disc_subfolder_when_the_flat_name_is_taken()
        {
            GivenComputedPath("Album [WEB][FLAC 16bit]", "CD 02", "File Name.mp3");
            var flat = Path.Combine(_artist.Path, "Album [WEB][FLAC 24bit]", "File Name.mp3");
            var expected = Path.Combine(_artist.Path, "Album [WEB][FLAC 24bit]", "CD 02", "File Name.mp3");
            Mocker.GetMock<IDiskProvider>().Setup(s => s.FileExists(flat)).Returns(true);
            Mocker.GetMock<IDiskProvider>().Setup(s => s.FileExists(expected)).Returns(false);
            _localtrack.KeptAlbumFolder = new AlbumFolder { Name = "Album [WEB][FLAC 24bit]", Flat = true };
            var source = _trackFile.Path;

            Subject.MoveTrackFile(_trackFile, _localtrack);

            Mocker.GetMock<IDiskTransferService>()
                .Verify(v => v.TransferFile(source, expected, TransferMode.Move, false), Times.Once());
        }

        [Test]
        public void should_use_the_computed_path_without_a_kept_folder()
        {
            var computed = GivenComputedPath("Album [WEB][FLAC 16bit]", "File Name.mp3");
            var source = _trackFile.Path;

            Subject.MoveTrackFile(_trackFile, _localtrack);

            Mocker.GetMock<IDiskTransferService>()
                .Verify(v => v.TransferFile(source, computed, TransferMode.Move, false), Times.Once());
        }
    }
}
