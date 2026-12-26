using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.Download;
using NzbDrone.Core.Extras;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.TrackImport;
using NzbDrone.Core.Music;
using NzbDrone.Core.Organizer;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.RootFolders;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Test.Common;
using NzbDrone.Test.Common.AutoMoq;

namespace NzbDrone.Core.Test.MediaFiles.TrackImport
{
    // The import with real files, from the download folder to the recycle bin
    [TestFixture]
    public class ReplaceTrackFilesFixture : CoreTest<ImportApprovedTracks>
    {
        private const int TrackCount = 3;

        private Artist _artist;
        private AlbumRelease _oldRelease;
        private string _library;
        private string _downloads;
        private string _recycleBin;
        private List<ImportDecision<LocalTrack>> _decisions;

        // what went to the database, null when nothing did
        private List<int> _replaced;

        private void GivenImport(bool sameRelease, bool sameFolder, bool existingFiles = true)
        {
            _replaced = null;
            _library = Path.Combine(TempFolder, "music", "Artist");
            _downloads = Path.Combine(TempFolder, "downloads", "Release");
            _recycleBin = Path.Combine(TempFolder, "recycle");

            _artist = new Artist { Id = 1, Path = _library, QualityProfile = new QualityProfile { Items = Qualities.QualityFixture.GetDefaultQualities() } };
            _oldRelease = new AlbumRelease { Id = 10, AlbumId = 5, Monitored = true, TrackCount = TrackCount };
            var newRelease = sameRelease ? _oldRelease : new AlbumRelease { Id = 11, AlbumId = 5, TrackCount = TrackCount };
            var album = new Album { Id = 5, ForeignAlbumId = "album", Artist = _artist, AlbumReleases = new List<AlbumRelease> { _oldRelease, newRelease }.Distinct().ToList() };

            Directory.CreateDirectory(Path.Combine(_library, "Album"));
            Directory.CreateDirectory(_downloads);

            var numbers = Enumerable.Range(1, TrackCount).ToList();
            var oldFiles = numbers.Select(n => new TrackFile { Id = 100 + n, AlbumId = 5, Artist = _artist, Path = Path.Combine(_library, "Album", $"0{n}.flac"), Quality = new QualityModel(Quality.FLAC) }).ToList();

            if (existingFiles)
            {
                oldFiles.ForEach(x => File.WriteAllText(x.Path, $"old {Path.GetFileName(x.Path)}"));
            }

            _oldRelease.Tracks = oldFiles.Select((x, i) => new Track { Id = i + 1, AbsoluteTrackNumber = i + 1, TrackFileId = x.Id, TrackFile = x }).ToList();

            _decisions = numbers.Select(n =>
            {
                var path = Path.Combine(_downloads, $"0{n}.flac");
                File.WriteAllText(path, $"new 0{n}.flac");

                return new ImportDecision<LocalTrack>(new LocalTrack
                {
                    Artist = _artist,
                    Album = album,
                    Release = newRelease,
                    Tracks = new List<Track> { sameRelease ? _oldRelease.Tracks.Value[n - 1] : new Track { Id = 20 + n, AbsoluteTrackNumber = n } },
                    Path = path,
                    Quality = new QualityModel(Quality.FLAC),
                    FileTrackInfo = new ParsedTrackInfo()
                });
            }).ToList();

            Mocker.GetMock<IConfigService>().SetupGet(x => x.RecycleBin).Returns(_recycleBin);
            Mocker.GetMock<IConfigService>().SetupGet(x => x.CopyUsingHardlinks).Returns(true);
            Mocker.GetMock<IImportScript>()
                .Setup(x => x.TryImport(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<LocalTrack>(), It.IsAny<TrackFile>(), It.IsAny<TransferMode>(), It.IsAny<DownloadClientItem>()))
                .Returns(ScriptImportDecision.DeferMove);
            Mocker.GetMock<IRootFolderService>().Setup(x => x.GetBestRootFolder(It.IsAny<string>())).Returns(new RootFolder { Path = Path.GetDirectoryName(_library) });
            Mocker.GetMock<IMediaFileService>().Setup(x => x.GetFilesByAlbum(5)).Returns(oldFiles);
            Mocker.GetMock<ITrackService>().Setup(x => x.GetTracksByRelease(_oldRelease.Id)).Returns(_oldRelease.Tracks.Value);
            Mocker.GetMock<IMediaFileService>()
                .Setup(x => x.CommitImport(newRelease, It.IsAny<List<TrackFile>>(), It.IsAny<List<TrackFile>>(), It.IsAny<int>()))
                .Callback((AlbumRelease r, List<TrackFile> replaced, List<TrackFile> imported, int tracks) => _replaced = replaced.Select(x => x.Id).ToList());
            Mocker.GetMock<IBuildFileNames>()
                .Setup(x => x.BuildTrackFilePath(It.IsAny<List<Track>>(), It.IsAny<Artist>(), It.IsAny<Album>(), It.IsAny<TrackFile>(), It.IsAny<string>(), It.IsAny<NamingConfig>(), It.IsAny<List<CustomFormat>>()))
                .Returns((List<Track> t, Artist a, Album b, TrackFile f, string e, NamingConfig n, List<CustomFormat> c) => Path.Combine(_library, sameFolder ? "Album" : "Other Edition", Path.GetFileName(f.Path)));

            Mocker.SetConstant(Mocker.Resolve<IDiskProvider>(FileSystemType.Actual));
            Mocker.SetConstant<IDiskTransferService>(Mocker.Resolve<DiskTransferService>());
            Mocker.SetConstant<IRecycleBinProvider>(Mocker.Resolve<RecycleBinProvider>());
            Mocker.SetConstant<IMoveTrackFiles>(Mocker.Resolve<TrackFileMovingService>());
            Mocker.SetConstant<IUpgradeMediaFiles>(Mocker.Resolve<UpgradeMediaFileService>());
        }

        // track 3 has no name it can get, or its tags can't be written once it is in place
        private void GivenFault(string fault)
        {
            if (fault == "name")
            {
                Mocker.GetMock<IBuildFileNames>()
                    .Setup(x => x.BuildTrackFilePath(It.IsAny<List<Track>>(), It.IsAny<Artist>(), It.IsAny<Album>(), It.Is<TrackFile>(f => f.Path.EndsWith("03.flac")), It.IsAny<string>(), It.IsAny<NamingConfig>(), It.IsAny<List<CustomFormat>>()))
                    .Throws(new PathTooLongException("File name too long"));
            }
            else
            {
                Mocker.GetMock<IAudioTagService>()
                    .Setup(x => x.WriteTags(It.Is<TrackFile>(f => f.Path.EndsWith("03.flac")), true, It.IsAny<bool>()))
                    .Throws(new UnauthorizedAccessException("Read-only"));
            }
        }

        // every file below a folder with its content, also in hidden folders
        private static Dictionary<string, string> Files(string folder)
        {
            return Directory.Exists(folder)
                ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(x => Path.GetRelativePath(folder, x), File.ReadAllText)
                : new Dictionary<string, string>();
        }

        private static Dictionary<string, string> Expected(string folder, string content, params int[] numbers)
        {
            return numbers.ToDictionary(n => Path.Combine(folder, $"0{n}.flac"), n => $"{content} 0{n}.flac");
        }

        [Test]
        public void should_replace_the_old_files_when_everything_lands([Values] bool sameRelease, [Values] bool sameFolder, [Values(ImportMode.Move, ImportMode.Copy)] ImportMode mode)
        {
            GivenImport(sameRelease, sameFolder);

            Subject.Import(_decisions, true, null, mode).Should().OnlyContain(x => x.Result == ImportResultType.Imported);

            Files(_library).Should().BeEquivalentTo(Expected(sameFolder ? "Album" : "Other Edition", "new", 1, 2, 3));
            Files(_recycleBin).Should().BeEquivalentTo(Expected(Path.Combine("Artist", "Album"), "old", 1, 2, 3));
            Files(_downloads).Should().BeEquivalentTo(mode == ImportMode.Move ? Expected("", "new") : Expected("", "new", 1, 2, 3));
            Directory.GetDirectories(Path.Combine(_library, "Album")).Should().BeEmpty();
            _replaced.Should().Equal(101, 102, 103);
            Mocker.GetMock<IExtraService>().Verify(x => x.ImportTrack(It.IsAny<LocalTrack>(), It.IsAny<TrackFile>(), It.IsAny<bool>()), Times.Exactly(3));
        }

        [Test]
        public void should_leave_everything_as_it_was_when_a_track_fails([Values] bool sameRelease, [Values] bool sameFolder, [Values(ImportMode.Move, ImportMode.Copy)] ImportMode mode, [Values("name", "tags")] string fault)
        {
            GivenImport(sameRelease, sameFolder);
            GivenFault(fault);

            var results = Subject.Import(_decisions, true, null, mode);

            results.Should().HaveCount(3).And.OnlyContain(x => x.Result == ImportResultType.Skipped);
            Files(_library).Should().BeEquivalentTo(Expected("Album", "old", 1, 2, 3));
            Files(_downloads).Should().BeEquivalentTo(Expected("", "new", 1, 2, 3));
            Files(_recycleBin).Should().BeEmpty();
            Directory.GetDirectories(_library, "*", SearchOption.AllDirectories).Should().BeEquivalentTo(new[] { Path.Combine(_library, "Album") });
            _replaced.Should().BeNull();
            _oldRelease.Monitored.Should().BeTrue();
            _oldRelease.Tracks.Value.Select(x => x.TrackFileId).Should().Equal(101, 102, 103);
            Mocker.GetMock<IExtraService>().Verify(x => x.ImportTrack(It.IsAny<LocalTrack>(), It.IsAny<TrackFile>(), It.IsAny<bool>()), Times.Never());
            ExceptionVerification.IgnoreWarns();
        }

        [TestCase("name")]
        [TestCase("tags")]
        public void should_not_replace_only_some_tracks_either_when_combining_with_existing_files(string fault)
        {
            GivenImport(true, true);
            GivenFault(fault);

            Subject.Import(_decisions, false, null, ImportMode.Move).Should().HaveCount(3).And.OnlyContain(x => x.Result == ImportResultType.Skipped);

            Files(_library).Should().BeEquivalentTo(Expected("Album", "old", 1, 2, 3));
            Files(_downloads).Should().BeEquivalentTo(Expected("", "new", 1, 2, 3));
            Files(_recycleBin).Should().BeEmpty();
            _replaced.Should().BeNull();
            ExceptionVerification.IgnoreWarns();
        }

        [TestCase("name")]
        [TestCase("tags")]
        public void should_keep_what_landed_of_an_album_that_replaces_nothing(string fault)
        {
            GivenImport(false, true, false);
            GivenFault(fault);
            Mocker.GetMock<IMediaFileService>().Setup(x => x.GetFilesByAlbum(5)).Returns(new List<TrackFile>());

            Subject.Import(_decisions, true, null, ImportMode.Move).Count(x => x.Result == ImportResultType.Imported).Should().Be(2);

            Files(_library).Should().BeEquivalentTo(Expected("Album", "new", 1, 2));
            Files(_downloads).Should().BeEquivalentTo(Expected("", "new", 3));
            ExceptionVerification.IgnoreWarns();
        }

        [Test]
        public void should_import_over_files_that_are_gone_from_disk()
        {
            GivenImport(false, true, false);

            Subject.Import(_decisions, true, null, ImportMode.Move).Should().OnlyContain(x => x.Result == ImportResultType.Imported);

            Files(_library).Should().BeEquivalentTo(Expected("Album", "new", 1, 2, 3));
            _replaced.Should().Equal(101, 102, 103);
        }

        [Test]
        public void should_not_replace_a_library_file_by_itself()
        {
            GivenImport(false, true);
            _decisions.ForEach(x =>
            {
                x.Item.ExistingFile = true;
                x.Item.Path = Path.Combine(_library, "Album", Path.GetFileName(x.Item.Path));
            });

            Subject.Import(_decisions, true).Should().OnlyContain(x => x.Result == ImportResultType.Imported);

            Files(_library).Should().BeEquivalentTo(Expected("Album", "old", 1, 2, 3));
            Files(_recycleBin).Should().BeEmpty();
        }
    }
}
