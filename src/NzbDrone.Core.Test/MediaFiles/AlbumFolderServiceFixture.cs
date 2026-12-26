using System.Collections.Generic;
using System.IO;
using System.Linq;
using FizzWare.NBuilder;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Music;
using NzbDrone.Core.Organizer;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Test.Common;

namespace NzbDrone.Core.Test.MediaFiles
{
    [TestFixture]
    public class AlbumFolderServiceFixture : CoreTest<AlbumFolderService>
    {
        private const string Hi = "Artist - Album (2020) [WEB][FLAC 24bit]-GRP";
        private const string Lo = "Artist - Album (2020) [WEB][FLAC 16bit]-GRP";

        private Artist _artist;
        private Album _album;

        [SetUp]
        public void Setup()
        {
            _artist = Builder<Artist>.CreateNew()
                .With(a => a.Path = @"C:\Music\Artist".AsOsAgnostic())
                .Build();

            _album = Builder<Album>.CreateNew()
                .With(a => a.Id = 7)
                .Build();

            Mocker.GetMock<IMediaFileService>()
                .Setup(s => s.GetFilesWithBasePath(It.IsAny<string>()))
                .Returns(new List<TrackFile>());
        }

        private string InArtist(params string[] parts)
        {
            return Path.Combine(new[] { _artist.Path }.Concat(parts).ToArray());
        }

        private TrackFile File(int id, int trackId, params string[] parts)
        {
            return new TrackFile
            {
                Id = id,
                AlbumId = _album.Id,
                Path = InArtist(parts),
                Tracks = new List<Track> { new Track { Id = trackId } }
            };
        }

        private void GivenAlbumFiles(params TrackFile[] files)
        {
            Mocker.GetMock<IMediaFileService>()
                .Setup(s => s.GetFilesByAlbum(_album.Id))
                .Returns(files.ToList());
        }

        [Test]
        public void pick_folder_should_take_the_folder_holding_most_files()
        {
            var folder = AlbumFolderService.PickFolder(_artist.Path, new[]
            {
                InArtist(Hi, "01.flac"), InArtist(Hi, "02.flac"), InArtist(Lo, "03.flac")
            });

            folder.Name.Should().Be(Hi);
            folder.Flat.Should().BeTrue();
        }

        [Test]
        public void pick_folder_should_see_disc_subfolders()
        {
            var folder = AlbumFolderService.PickFolder(_artist.Path, new[]
            {
                InArtist(Hi, "CD 01", "01.flac"), InArtist(Hi, "CD 02", "01.flac")
            });

            folder.Name.Should().Be(Hi);
            folder.Flat.Should().BeFalse();
        }

        [Test]
        public void pick_folder_should_ignore_files_outside_an_album_folder()
        {
            AlbumFolderService.PickFolder(_artist.Path, new[]
            {
                InArtist("loose.flac"), @"C:\Elsewhere\Album\01.flac".AsOsAgnostic(), null
            }).Should().BeNull();
        }

        [Test]
        public void pick_folder_should_break_ties_by_name()
        {
            // deterministic, not clever: ordinal order
            AlbumFolderService.PickFolder(_artist.Path, new[] { InArtist(Hi, "01.flac"), InArtist(Lo, "02.flac") })
                .Name.Should().Be(Lo);
        }

        [Test]
        public void apply_should_swap_the_album_folder_and_keep_the_disc_subfolder()
        {
            AlbumFolderService.Apply(_artist, InArtist(Lo, "CD 02", "01.flac"), new AlbumFolder { Name = Hi })
                .Should().Be(InArtist(Hi, "CD 02", "01.flac"));
        }

        [Test]
        public void apply_should_drop_the_disc_subfolder_for_a_flat_album_folder()
        {
            AlbumFolderService.Apply(_artist, InArtist(Lo, "CD 02", "01.flac"), new AlbumFolder { Name = Hi, Flat = true })
                .Should().Be(InArtist(Hi, "01.flac"));
        }

        [Test]
        public void apply_should_leave_paths_it_cannot_place()
        {
            var folder = new AlbumFolder { Name = Hi, Flat = true };

            AlbumFolderService.Apply(_artist, InArtist("01.flac"), folder).Should().Be(InArtist("01.flac"));
            AlbumFolderService.Apply(_artist, InArtist(Lo, "01.flac"), null).Should().Be(InArtist(Lo, "01.flac"));
            AlbumFolderService.Apply(_artist, @"C:\Elsewhere\Album\01.flac".AsOsAgnostic(), folder)
                .Should().Be(@"C:\Elsewhere\Album\01.flac".AsOsAgnostic());
        }

        [Test]
        public void kept_folder_should_be_where_the_files_this_import_does_not_replace_are()
        {
            GivenAlbumFiles(File(1, 11, Lo, "01.flac"), File(2, 12, Lo, "02.flac"), File(3, 13, Hi, "03.flac"));

            // tracks 11 + 12 are being replaced: only track 13's file stays
            Subject.GetKeptFolder(_artist, _album.Id, new HashSet<int> { 11, 12 }).Name.Should().Be(Hi);
        }

        [Test]
        public void kept_folder_should_be_null_when_the_import_replaces_every_file()
        {
            GivenAlbumFiles(File(1, 11, Lo, "01.flac"), File(2, 12, Lo, "02.flac"));

            Subject.GetKeptFolder(_artist, _album.Id, new HashSet<int> { 11, 12 }).Should().BeNull();
        }

        [Test]
        public void kept_folder_should_be_null_when_another_album_shares_it()
        {
            GivenAlbumFiles(File(1, 11, "07.Singles", "Numb.mp3"));

            Mocker.GetMock<IMediaFileService>()
                .Setup(s => s.GetFilesWithBasePath(InArtist("07.Singles")))
                .Returns(new List<TrackFile> { new TrackFile { AlbumId = _album.Id }, new TrackFile { AlbumId = 99 } });

            Subject.GetKeptFolder(_artist, _album.Id, new HashSet<int> { 12 }).Should().BeNull();
        }

        [Test]
        public void kept_folder_should_ignore_unmapped_files_in_it()
        {
            GivenAlbumFiles(File(1, 11, Lo, "01.flac"));

            Mocker.GetMock<IMediaFileService>()
                .Setup(s => s.GetFilesWithBasePath(InArtist(Lo)))
                .Returns(new List<TrackFile> { new TrackFile { AlbumId = _album.Id }, new TrackFile { AlbumId = 0 } });

            Subject.GetKeptFolder(_artist, _album.Id, new HashSet<int> { 12 }).Name.Should().Be(Lo);
        }

        // the naming format gives every incoming file the path it has here
        private List<LocalTrack> Incoming(params string[][] paths)
        {
            Mocker.GetMock<IBuildFileNames>()
                .Setup(s => s.BuildTrackFilePath(It.IsAny<List<Track>>(), _artist, _album, It.IsAny<TrackFile>(), It.IsAny<string>(), It.IsAny<NamingConfig>(), It.IsAny<List<CustomFormat>>()))
                .Returns((List<Track> t, Artist a, Album b, TrackFile f, string e, NamingConfig n, List<CustomFormat> c) => InArtist(paths[t.Single().Id]));

            return paths.Select((x, i) => new LocalTrack
            {
                Path = $@"C:\downloads\{i}.flac".AsOsAgnostic(),
                Artist = _artist,
                Album = _album,
                Tracks = new List<Track> { new Track { Id = i, AlbumRelease = new AlbumRelease() } }
            }).ToList();
        }

        [Test]
        public void new_folder_should_be_the_one_most_incoming_files_would_get()
        {
            var folder = Subject.GetNewFolder(Incoming(new[] { Lo, "01.flac" }, new[] { Hi, "CD 01", "02.flac" }, new[] { Hi, "CD 02", "03.flac" }));

            folder.Name.Should().Be(Hi);
            folder.Flat.Should().BeFalse();
        }

        [Test]
        public void new_folder_should_be_null_when_the_files_agree()
        {
            Subject.GetNewFolder(Incoming(new[] { Hi, "CD 01", "01.flac" }, new[] { Hi, "CD 02", "01.flac" })).Should().BeNull();
        }

        [Test]
        public void new_folder_should_be_null_when_two_files_would_get_the_same_path()
        {
            Subject.GetNewFolder(Incoming(new[] { Lo, "01.flac" }, new[] { Hi, "01.flac" })).Should().BeNull();
        }

        [Test]
        public void new_folder_should_be_null_when_another_album_shares_it()
        {
            Mocker.GetMock<IMediaFileService>()
                .Setup(s => s.GetFilesWithBasePath(InArtist("07.Singles")))
                .Returns(new List<TrackFile> { new TrackFile { AlbumId = 99 } });

            Subject.GetNewFolder(Incoming(new[] { "07.Singles", "01.flac" }, new[] { "07.Singles", "02.flac" }, new[] { Hi, "03.flac" })).Should().BeNull();
        }

        [Test]
        public void rename_folder_should_be_the_one_most_files_would_get_with_the_formats_own_layout()
        {
            GivenAlbumFiles(File(1, 11, "old a", "01.flac"), File(2, 12, "old b", "02.flac"), File(3, 13, "old c", "03.flac"));

            Mocker.GetMock<IBuildFileNames>()
                .Setup(s => s.BuildTrackFilePath(It.IsAny<List<Track>>(), _artist, _album, It.IsAny<TrackFile>(), It.IsAny<string>(), It.IsAny<NamingConfig>(), It.IsAny<List<CustomFormat>>()))
                .Returns((List<Track> t, Artist a, Album b, TrackFile f, string e, NamingConfig n, List<CustomFormat> c) =>
                    InArtist(f.Id == 3 ? Lo : Hi, f.Id + ".flac"));

            var folder = Subject.GetRenameFolder(_artist, _album);

            folder.Name.Should().Be(Hi);
            folder.Flat.Should().BeFalse();
        }
    }
}
