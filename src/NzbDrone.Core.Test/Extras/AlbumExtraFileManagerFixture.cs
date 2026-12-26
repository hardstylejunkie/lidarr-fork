using System.IO;
using System.Linq;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Extras.Files;
using NzbDrone.Core.Extras.Others;
using NzbDrone.Core.Music;
using NzbDrone.Core.Organizer;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Test.Common;

namespace NzbDrone.Core.Test.Extras
{
    [TestFixture]
    public class AlbumExtraFileManagerFixture : DbTest
    {
        private const int AlbumId = 4;

        private readonly string _source = @"C:\downloads\CD2\cover.jpg".AsOsAgnostic();

        private Artist _artist;
        private string _destination;
        private OtherExtraFileService _records;
        private AlbumExtraFileManager _manager;

        [SetUp]
        public void Setup()
        {
            _artist = new Artist { Id = 1, Name = "Example", Path = @"C:\Music\Example".AsOsAgnostic() };
            _destination = Path.Combine(_artist.Path, "Album", "cover.jpg");
            _records = new OtherExtraFileService(Mocker.Resolve<OtherExtraFileRepository>(), null, null, null, TestLogger);

            var config = NamingConfig.Default;
            config.RenameTracks = true;
            Mocker.GetMock<INamingConfigService>().Setup(x => x.GetConfig()).Returns(config);
            Mocker.GetMock<IDiskProvider>().Setup(x => x.GetFileSize(_source)).Returns(100);

            _manager = new AlbumExtraFileManager(Mocker.GetMock<IConfigService>().Object, Mocker.GetMock<INamingConfigService>().Object, Mocker.GetMock<IDiskTransferService>().Object, Mocker.GetMock<IDiskProvider>().Object, _records, TestLogger);
        }

        private string Import(string source)
        {
            return _manager.ImportAlbumExtras(_artist, AlbumId, new[] { new AlbumExtraFileImport(source, _destination) }).Single().RelativePath;
        }

        private void GivenExistingFile(long size)
        {
            Mocker.GetMock<IDiskProvider>().Setup(x => x.FileExists(_destination)).Returns(true);
            Mocker.GetMock<IDiskProvider>().Setup(x => x.GetFileSize(_destination)).Returns(size);
        }

        [TestCase("Disc ONE", false)]
        [TestCase("Disc TWO", true)]
        [TestCase("Disc THREE", true)]
        public void should_keep_logs_that_only_have_the_same_size(string text, bool distinct)
        {
            _artist.Path = Path.Combine(TempFolder, "Music", "Example");
            _destination = Path.Combine(_artist.Path, "Album", "eac.log");
            var dir = Path.Combine(TempFolder, "downloads", "CD2");
            var source = Path.Combine(dir, "eac.log");
            Directory.CreateDirectory(dir);
            Directory.CreateDirectory(Path.GetDirectoryName(_destination));
            File.WriteAllText(source, text);
            File.WriteAllText(_destination, "Disc ONE");

            var disk = Mocker.GetMock<IDiskProvider>();
            disk.Setup(x => x.FileExists(It.IsAny<string>())).Returns((string p) => File.Exists(p));
            disk.Setup(x => x.GetFileSize(It.IsAny<string>())).Returns((string p) => new FileInfo(p).Length);
            disk.Setup(x => x.GetFiles(dir, true)).Returns(Directory.GetFiles(dir));

            var recorded = Import(source);
            var directory = new Mock<System.IO.Abstractions.IDirectoryInfo>();
            directory.SetupGet(d => d.FullName).Returns(dir);
            Mocker.GetMock<NzbDrone.Core.MediaFiles.IDiskScanService>().Setup(s => s.GetAudioFiles(dir, true)).Returns(System.Array.Empty<System.IO.Abstractions.IFileInfo>());
            var cleanup = Mocker.Resolve<NzbDrone.Core.MediaFiles.DownloadedTracksImportService>().ShouldDeleteFolder(directory.Object, _artist);
            var copies = Mocker.GetMock<IDiskTransferService>().Invocations.Count(x => x.Method.Name == "TransferFile");
            TestContext.WriteLine($"CASE new log {text}, existing Disc ONE, stored {recorded}, copies {copies}, allows cleanup {cleanup}");
            recorded.Should().Be(Path.Combine("Album", distinct ? "CD2 - eac.log" : "eac.log"));
            copies.Should().Be(distinct ? 1 : 0);
        }

        [TestCase(1, false)]
        [TestCase(2, false)]
        [TestCase(1, true)]
        public void should_move_a_file_once_on_rename_and_record_where_it_is(int copies, bool sameDirectory)
        {
            _artist.Path = Path.Combine(TempFolder, "Music", "Example");
            var oldFolder = Path.Combine(_artist.Path, "Before");
            var folder = sameDirectory ? "Before" : "After";
            var newFolder = Path.Combine(_artist.Path, folder);
            var oldPath = Path.Combine(oldFolder, "eac.log");
            var newPath = Path.Combine(newFolder, "eac.log");
            Directory.CreateDirectory(oldFolder);
            File.WriteAllText(oldPath, "Disc ONE");
            var disk = Mocker.GetMock<IDiskProvider>();
            disk.Setup(x => x.GetParentFolder(It.IsAny<string>())).Returns((string p) => Path.GetDirectoryName(p));
            disk.Setup(x => x.FileExists(It.IsAny<string>())).Returns((string p) => File.Exists(p));
            disk.Setup(x => x.CreateFolder(It.IsAny<string>())).Callback((string p) => Directory.CreateDirectory(p));
            disk.Setup(x => x.MoveFile(It.IsAny<string>(), It.IsAny<string>(), false)).Callback((string a, string b, bool _) =>
            {
                if (a == b)
                {
                    throw new IOException("Source and destination are the same");
                }

                File.Move(a, b);
            });
            _records.Upsert(Enumerable.Range(1, copies).Select(_ => new OtherExtraFile { AlbumId = AlbumId, ArtistId = _artist.Id, RelativePath = Path.Combine("Before", "eac.log"), Extension = ".log" }).ToList());
            var renamed = new NzbDrone.Core.MediaFiles.RenamedTrackFile
            {
                PreviousPath = Path.Combine(oldFolder, "01.flac"),
                TrackFile = new NzbDrone.Core.MediaFiles.TrackFile { AlbumId = AlbumId, Path = Path.Combine(newFolder, "01 New.flac") }
            };

            var moved = _manager.MoveFilesAfterRename(_artist, new System.Collections.Generic.List<NzbDrone.Core.MediaFiles.RenamedTrackFile> { renamed }).Count();
            var attempts = disk.Invocations.Count(x => x.Method.Name == "MoveFile");
            var records = _records.GetFilesByArtist(_artist.Id).Select(x => x.RelativePath).ToList();
            TestContext.WriteLine($"CASE rename {copies} rows, same folder {sameDirectory}, file present {File.Exists(newPath)}, moves {attempts}, reported {moved}, records {string.Join(",", records)}");
            File.ReadAllText(newPath).Should().Be("Disc ONE");
            records.Should().BeEquivalentTo(new[] { Path.Combine(folder, "eac.log") });
            attempts.Should().Be(sameDirectory ? 0 : 1);
        }

        // Two folders of one album become one, both with a cover of their own. The third file is gone from disk.
        [Test]
        public void should_keep_both_files_and_go_on_after_a_failure_on_rename()
        {
            _artist.Path = Path.Combine(TempFolder, "Music", "Example");
            string At(params string[] x) => Path.Combine(x.Prepend(_artist.Path).ToArray());
            Directory.CreateDirectory(At("A", "Scans"));
            Directory.CreateDirectory(At("B"));
            File.WriteAllText(At("A", "cover.jpg"), "one");
            File.WriteAllText(At("A", "Scans", "back.jpg"), "back");
            File.WriteAllText(At("B", "cover.jpg"), "two");

            var disk = Mocker.GetMock<IDiskProvider>();
            disk.Setup(x => x.GetParentFolder(It.IsAny<string>())).Returns((string p) => Path.GetDirectoryName(p));
            disk.Setup(x => x.FileExists(It.IsAny<string>())).Returns((string p) => File.Exists(p));
            disk.Setup(x => x.GetFileSize(It.IsAny<string>())).Returns((string p) => new FileInfo(p).Length);
            disk.Setup(x => x.CreateFolder(It.IsAny<string>())).Callback((string p) => Directory.CreateDirectory(p));
            disk.Setup(x => x.MoveFile(It.IsAny<string>(), It.IsAny<string>(), false)).Callback((string a, string b, bool _) => File.Move(a, b));

            _records.Upsert(new[] { "A/gone.log", "A/cover.jpg", "A/Scans/back.jpg", "B/cover.jpg", "AB/other.jpg" }
                .Select(x => new OtherExtraFile { AlbumId = AlbumId, ArtistId = _artist.Id, RelativePath = x.Replace('/', Path.DirectorySeparatorChar), Extension = ".jpg" }).ToList());

            var renamed = new[] { "A", "B" }.Select((x, i) => new NzbDrone.Core.MediaFiles.RenamedTrackFile
            {
                PreviousPath = At(x, $"{i}.flac"),
                TrackFile = new NzbDrone.Core.MediaFiles.TrackFile { AlbumId = AlbumId, Path = At("New", $"{i}.flac") }
            }).ToList();

            _manager.MoveFilesAfterRename(_artist, renamed).Should().HaveCount(3);

            File.ReadAllText(At("New", "cover.jpg")).Should().Be("one");
            File.ReadAllText(At("New", "B - cover.jpg")).Should().Be("two");
            File.ReadAllText(At("New", "Scans", "back.jpg")).Should().Be("back");
            _records.GetFilesByArtist(_artist.Id).Select(x => x.RelativePath.Replace(Path.DirectorySeparatorChar, '/')).Should()
                .BeEquivalentTo(new[] { "A/gone.log", "New/cover.jpg", "New/Scans/back.jpg", "New/B - cover.jpg", "AB/other.jpg" });
            ExceptionVerification.ExpectedWarns(1);
        }

        [TestCase(1)]
        [TestCase(2)]
        public void should_keep_one_record_per_file(int passes)
        {
            for (var pass = 0; pass < passes; pass++)
            {
                Import(_destination).Should().Be(Path.Combine("Album", "cover.jpg"));
            }

            _records.GetFilesByArtist(_artist.Id).Should().ContainSingle();
            _records.FindByPath(_artist.Id, Path.Combine("Album", "cover.jpg")).Should().NotBeNull();
        }

        [Test]
        public void should_remove_records_a_file_got_twice_before()
        {
            var path = Path.Combine("Album", "cover.jpg");
            _records.Upsert(Enumerable.Range(1, 3).Select(_ => new OtherExtraFile { ArtistId = _artist.Id, AlbumId = AlbumId, RelativePath = path, Extension = ".jpg" }).ToList());
            _records.Upsert(new OtherExtraFile { ArtistId = _artist.Id, AlbumId = AlbumId, RelativePath = "other.jpg", Extension = ".jpg" });

            _records.FindByPath(_artist.Id, path).Should().NotBeNull();
            Import(_destination);

            _records.GetFilesByArtist(_artist.Id).Select(x => x.RelativePath).Should().BeEquivalentTo(new[] { path, "other.jpg" });
        }

        [TestCase(20, 20)]
        [TestCase(200, 100)]
        [TestCase(200, 240)]
        [TestCase(5, 250)]
        public void should_give_every_colliding_file_a_name_that_fits(int origin, int name)
        {
            // two bytes per letter: the limit counts bytes
            var folder = new string('ö', origin / 2);
            var file = new string('é', name / 2) + ".log";
            var destination = Path.Combine(_artist.Path, "Album", file);
            var taken = new[] { destination };
            Mocker.GetMock<IDiskProvider>().Setup(x => x.FileExists(It.IsAny<string>())).Returns((string x) => taken.Contains(x));

            var imports = Enumerable.Range(1, 3).Select(x => new AlbumExtraFileImport(Path.Combine(@"C:\downloads".AsOsAgnostic(), $"{x}", folder, file), destination)).ToList();
            var names = _manager.ImportAlbumExtras(_artist, AlbumId, imports).Select(x => Path.GetFileName(x.RelativePath)).ToList();

            names.Should().HaveCount(3).And.OnlyHaveUniqueItems().And.NotContain(file);
            names.Should().OnlyContain(x => System.Text.Encoding.UTF8.GetByteCount(x) <= 255 && x.StartsWith("ö") && x.EndsWith(".log"));
        }

        [Test]
        public void should_report_an_extra_that_can_not_be_transferred_and_import_the_others()
        {
            Mocker.GetMock<IDiskTransferService>()
                .Setup(x => x.TransferFile(_source, It.IsAny<string>(), It.IsAny<TransferMode>(), It.IsAny<bool>()))
                .Throws(new IOException("Disk full"));

            var other = new AlbumExtraFileImport(@"C:\downloads\CD2\eac.log".AsOsAgnostic(), Path.Combine(_artist.Path, "Album", "eac.log"));

            Assert.Throws<IOException>(() => _manager.ImportAlbumExtras(_artist, AlbumId, new[] { new AlbumExtraFileImport(_source, _destination), other }))
                .Message.Should().Contain("cover.jpg").And.NotContain("eac.log");

            _records.GetFilesByArtist(_artist.Id).Select(x => x.RelativePath).Should().Equal(Path.Combine("Album", "eac.log"));
            ExceptionVerification.ExpectedWarns(1);
        }

        [Test]
        public void should_not_overwrite_a_different_file()
        {
            GivenExistingFile(999);

            Import(_source).Should().Be(Path.Combine("Album", "CD2 - cover.jpg"));

            Mocker.GetMock<IDiskTransferService>().Verify(x => x.TransferFile(_source, _destination, It.IsAny<TransferMode>(), It.IsAny<bool>()), Times.Never());
            Mocker.GetMock<IDiskTransferService>().Verify(x => x.TransferFile(_source, Path.Combine(_artist.Path, "Album", "CD2 - cover.jpg"), It.IsAny<TransferMode>(), false), Times.Once());
        }
    }
}
