using System.Collections.Generic;
using System.IO;
using System.Linq;
using FizzWare.NBuilder;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Commands;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Music;
using NzbDrone.Core.Organizer;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Test.Common;

namespace NzbDrone.Core.Test.MediaFiles
{
    public class RenameTrackFileServiceFixture : CoreTest<RenameTrackFileService>
    {
        private Artist _artist;
        private List<TrackFile> _trackFiles;

        [SetUp]
        public void Setup()
        {
            _artist = Builder<Artist>.CreateNew()
                                     .Build();

            _trackFiles = Builder<TrackFile>.CreateListOfSize(2)
                                                .All()
                                                .With(e => e.Artist = _artist)
                                                .Build()
                                                .ToList();

            Mocker.GetMock<IArtistService>()
                  .Setup(s => s.GetArtist(_artist.Id))
                  .Returns(_artist);
        }

        private void GivenNoTrackFiles()
        {
            Mocker.GetMock<IMediaFileService>()
                  .Setup(s => s.Get(It.IsAny<IEnumerable<int>>()))
                  .Returns(new List<TrackFile>());
        }

        private void GivenTrackFiles()
        {
            Mocker.GetMock<IMediaFileService>()
                  .Setup(s => s.Get(It.IsAny<IEnumerable<int>>()))
                  .Returns(_trackFiles);
        }

        private void GivenMovedFiles()
        {
            Mocker.GetMock<IMoveTrackFiles>()
                  .Setup(s => s.MoveTrackFile(It.IsAny<TrackFile>(), _artist));
        }

        [Test]
        public void should_not_publish_event_if_no_files_to_rename()
        {
            GivenNoTrackFiles();

            Subject.Execute(new RenameFilesCommand(_artist.Id, new List<int> { 1 }));

            Mocker.GetMock<IEventAggregator>()
                  .Verify(v => v.PublishEvent(It.IsAny<ArtistRenamedEvent>()), Times.Never());
        }

        [Test]
        public void should_not_publish_event_if_no_files_are_renamed()
        {
            GivenTrackFiles();

            Mocker.GetMock<IMoveTrackFiles>()
                  .Setup(s => s.MoveTrackFile(It.IsAny<TrackFile>(), It.IsAny<Artist>()))
                  .Throws(new SameFilenameException("Same file name", "Filename"));

            Subject.Execute(new RenameFilesCommand(_artist.Id, new List<int> { 1 }));

            Mocker.GetMock<IEventAggregator>()
                  .Verify(v => v.PublishEvent(It.IsAny<ArtistRenamedEvent>()), Times.Never());
        }

        [Test]
        public void should_publish_event_if_files_are_renamed()
        {
            GivenTrackFiles();
            GivenMovedFiles();

            Subject.Execute(new RenameFilesCommand(_artist.Id, new List<int> { 1 }));

            Mocker.GetMock<IEventAggregator>()
                  .Verify(v => v.PublishEvent(It.IsAny<ArtistRenamedEvent>()), Times.Once());
        }

        [Test]
        public void should_update_moved_files()
        {
            GivenTrackFiles();
            GivenMovedFiles();

            Subject.Execute(new RenameFilesCommand(_artist.Id, new List<int> { 1 }));

            Mocker.GetMock<IMediaFileService>()
                  .Verify(v => v.Update(It.IsAny<TrackFile>()), Times.Exactly(2));
        }

        [Test]
        public void should_get_trackfiles_by_ids_only()
        {
            GivenTrackFiles();
            GivenMovedFiles();

            var files = new List<int> { 1 };

            Subject.Execute(new RenameFilesCommand(_artist.Id, files));

            Mocker.GetMock<IMediaFileService>()
                  .Verify(v => v.Get(files), Times.Once());
        }

        [Test]
        public void rename_preview_should_gather_the_album_in_one_folder()
        {
            var artist = Builder<Artist>.CreateNew()
                .With(a => a.Path = @"C:\Music\Artist".AsOsAgnostic())
                .Build();
            var album = Builder<Album>.CreateNew().Build();
            var files = Builder<TrackFile>.CreateListOfSize(2).All().With(f => f.AlbumId = album.Id).Build().ToList();
            files[0].Path = Path.Combine(artist.Path, "Album [WEB][FLAC 24bit]", "01.flac");
            files[1].Path = Path.Combine(artist.Path, "Album [WEB][FLAC 16bit]", "02.flac");
            var release = new AlbumRelease { Album = album };
            var tracks = files.Select(f => new Track { TrackFileId = f.Id, AlbumRelease = release, AbsoluteTrackNumber = f.Id }).ToList();

            Mocker.GetMock<IArtistService>().Setup(s => s.GetArtist(artist.Id)).Returns(artist);
            Mocker.GetMock<ITrackService>().Setup(s => s.GetTracksByAlbum(album.Id)).Returns(tracks);
            Mocker.GetMock<IMediaFileService>().Setup(s => s.GetFilesByAlbum(album.Id)).Returns(files);
            Mocker.GetMock<IAlbumService>().Setup(s => s.GetAlbum(album.Id)).Returns(album);
            Mocker.GetMock<IBuildFileNames>()
                .Setup(s => s.BuildTrackFilePath(It.IsAny<List<Track>>(), artist, album, It.IsAny<TrackFile>(), It.IsAny<string>(), It.IsAny<NamingConfig>(), It.IsAny<List<CustomFormat>>()))
                .Returns((List<Track> t, Artist a, Album b, TrackFile f, string e, NamingConfig n, List<CustomFormat> c) => f.Path);
            Mocker.GetMock<IAlbumFolderService>()
                .Setup(s => s.GetRenameFolder(artist, album))
                .Returns(new AlbumFolder { Name = "Album [WEB][FLAC 24bit]" });

            var previews = Subject.GetRenamePreviews(artist.Id, album.Id);

            previews.Should().ContainSingle();
            previews.Single().TrackFileId.Should().Be(files[1].Id);
            previews.Single().NewPath.Should().Be(Path.Combine(artist.Path, "Album [WEB][FLAC 24bit]", "02.flac"));
        }
    }
}
