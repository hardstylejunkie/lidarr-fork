using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FizzWare.NBuilder;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Extras;
using NzbDrone.Core.Extras.Files;
using NzbDrone.Core.Extras.Lyrics;
using NzbDrone.Core.Extras.Others;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.MediaFiles.TrackImport;
using NzbDrone.Core.MediaFiles.TrackImport.Identification;
using NzbDrone.Core.MediaFiles.TrackImport.Manual;
using NzbDrone.Core.MediaFiles.TrackImport.Specifications;
using NzbDrone.Core.Messaging.Events;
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
    [TestFixture]
    public class ImportAlbumFixture : DbTest<ImportApprovedTracks, TrackFile>
    {
        private string Library => Path.Combine(TempFolder, "music", "Artist");
        private string Downloads => Path.Combine(TempFolder, "downloads");
        private string Bin => Path.Combine(TempFolder, "bin");
        private Artist _artist;
        private MediaFileService _media;
        private ReleaseService _releases;
        private TrackService _tracks;
        private IDiskProvider _disk;

        [SetUp]
        public void Prepare()
        {
            var metadata = Db.Insert(Builder<ArtistMetadata>.CreateNew().BuildNew());
            _artist = Builder<Artist>.CreateNew().With(a => a.ArtistMetadataId = metadata.Id).BuildNew();
            _artist.Name = "Artist";
            _artist.Path = Library;
            _artist.Metadata = metadata;
            _artist.QualityProfile = new QualityProfile { Items = Qualities.QualityFixture.GetDefaultQualities() };
            Db.Insert(_artist);
            var events = Mocker.GetMock<IEventAggregator>();
            _media = new MediaFileService(Mocker.Resolve<MediaFileRepository>(), events.Object, TestLogger);
            _releases = new ReleaseService(Mocker.Resolve<ReleaseRepository>(), events.Object);
            _tracks = new TrackService(Mocker.Resolve<TrackRepository>(), TestLogger);
            events.Setup(x => x.PublishEvent(It.IsAny<TrackFileDeletedEvent>())).Callback<TrackFileDeletedEvent>(e => _tracks.Handle(e));
            Mocker.SetConstant<IMediaFileService>(_media);
            Mocker.SetConstant<IReleaseService>(_releases);
            Mocker.SetConstant<ITrackService>(_tracks);
            Mocker.GetMock<IConfigService>().SetupGet(x => x.RecycleBin).Returns(Bin);
            Mocker.GetMock<IConfigService>().SetupGet(x => x.CopyUsingHardlinks).Returns(true);
            Mocker.GetMock<IImportScript>()
                .Setup(x => x.TryImport(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<LocalTrack>(), It.IsAny<TrackFile>(), It.IsAny<TransferMode>(), It.IsAny<NzbDrone.Core.Download.DownloadClientItem>()))
                .Returns(ScriptImportDecision.DeferMove);
            Mocker.GetMock<IRootFolderService>().Setup(x => x.GetBestRootFolder(It.IsAny<string>())).Returns(new RootFolder { Path = Path.GetDirectoryName(Library) });
            Mocker.GetMock<IBuildFileNames>()
                .Setup(x => x.BuildTrackFilePath(It.IsAny<List<Track>>(), It.IsAny<Artist>(), It.IsAny<Album>(), It.IsAny<TrackFile>(), It.IsAny<string>(), It.IsAny<NamingConfig>(), It.IsAny<List<NzbDrone.Core.CustomFormats.CustomFormat>>()))
                .Returns((List<Track> t, Artist a, Album b, TrackFile f, string e, NamingConfig n, List<NzbDrone.Core.CustomFormats.CustomFormat> c) => Path.Combine(Library, b.Title, Path.GetFileName(f.Path)));

            _disk = Mocker.Resolve<IDiskProvider>(FileSystemType.Actual);
            Mocker.SetConstant(_disk);
            Mocker.SetConstant<IDiskTransferService>(Mocker.Resolve<DiskTransferService>());
            Mocker.SetConstant<IRecycleBinProvider>(Mocker.Resolve<RecycleBinProvider>());
            Mocker.SetConstant<IAlbumFolderService>(Mocker.Resolve<AlbumFolderService>());
            Mocker.SetConstant<IMoveTrackFiles>(Mocker.Resolve<TrackFileMovingService>());
            Mocker.SetConstant<IUpgradeMediaFiles>(Mocker.Resolve<UpgradeMediaFileService>());
        }

        private List<ImportDecision<LocalTrack>> AlbumInput(string name, bool same = false)
        {
            var album = Builder<Album>.CreateNew().With(a => a.ArtistMetadataId = _artist.ArtistMetadataId).BuildNew();
            album.Artist = _artist;
            album.Title = name;
            album.ForeignAlbumId = Guid.NewGuid().ToString();
            Db.Insert(album);
            Mocker.GetMock<IAlbumService>().Setup(x => x.GetAlbum(album.Id)).Returns(album);

            var releases = Builder<AlbumRelease>.CreateListOfSize(2).All().With(x => x.AlbumId = album.Id).BuildListOfNew().ToList();
            releases[0].Monitored = true;
            releases[1].Monitored = false;
            foreach (var release in releases)
            {
                release.ForeignReleaseId = Guid.NewGuid().ToString();
                release.TrackCount = 3;
                release.Album = album;
            }

            Db.InsertMany(releases);
            album.AlbumReleases = releases;
            var files = Builder<TrackFile>.CreateListOfSize(3).All().With(x => x.AlbumId = album.Id).BuildListOfNew().ToList();
            Directory.CreateDirectory(Path.Combine(Library, name));
            Directory.CreateDirectory(Path.Combine(Downloads, name));
            for (var i = 0; i < files.Count; i++)
            {
                files[i].Path = Path.Combine(Library, name, $"0{i + 1}.flac");
                files[i].Quality = new QualityModel(Quality.FLAC);
                File.WriteAllText(files[i].Path, $"old{i + 1}");
            }

            Db.InsertMany(files);
            foreach (var release in releases)
            {
                var tracks = Builder<Track>.CreateListOfSize(3).All().With(x => x.AlbumReleaseId = release.Id).BuildListOfNew().ToList();
                for (var i = 0; i < tracks.Count; i++)
                {
                    tracks[i].ForeignTrackId = Guid.NewGuid().ToString();
                    tracks[i].AbsoluteTrackNumber = i + 1;
                    tracks[i].TrackFileId = release.Monitored ? files[i].Id : 0;
                    tracks[i].TrackFile = release.Monitored ? files[i] : null;
                }

                Db.InsertMany(tracks);
                release.Tracks = tracks;
            }

            var incoming = releases[same ? 0 : 1];
            var decisions = incoming.Tracks.Value.Select((t, i) =>
            {
                var path = Path.Combine(Downloads, name, $"0{i + 1}.flac");
                File.WriteAllText(path, $"new{i + 1}");
                return new ImportDecision<LocalTrack>(new LocalTrack
                {
                    Path = path,
                    Album = album,
                    Artist = _artist,
                    Release = incoming,
                    Quality = new QualityModel(Quality.FLAC),
                    FileTrackInfo = new ParsedTrackInfo(),
                    Tracks = new List<Track> { t }
                });
            }).ToList();

            _media.GetFilesByAlbum(album.Id).Should().HaveCount(3);
            return decisions;
        }

        private void FailOn(string change)
        {
            using var connection = Db.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = $"CREATE TRIGGER import_failure BEFORE {change} BEGIN SELECT RAISE(ABORT, 'review fault'); END";
            command.ExecuteNonQuery();
        }

        private static string[] Read(string path)
        {
            return Directory.Exists(path) ? Directory.GetFiles(path, "*.flac", SearchOption.AllDirectories).OrderBy(x => x).Select(File.ReadAllText).ToArray() : Array.Empty<string>();
        }

        private static string[] Visible(string path)
        {
            return Directory.GetFiles(path, "*.flac").OrderBy(x => x).Select(File.ReadAllText).ToArray();
        }

        [TestCase("control")]
        [TestCase("tags")]
        [TestCase("insert")]
        [TestCase("delete")]
        [TestCase("link")]
        [TestCase("next-album")]
        public void should_keep_files_and_links_whatever_step_fails(string fault)
        {
            var decisions = AlbumInput("First");
            var first = decisions[0].Item;
            var oldId = first.Album.AlbumReleases.Value.Single(r => r.Monitored).Id;
            var releaseId = first.Release.Id;
            if (fault == "tags")
            {
                Mocker.GetMock<IAudioTagService>().Setup(x => x.WriteTags(It.Is<TrackFile>(f => f.Path.EndsWith("03.flac")), true, It.IsAny<bool>()))
                    .Throws(new IOException("review fault"));
                ExceptionVerification.IgnoreWarns();
            }

            if (fault == "insert")
            {
                FailOn("INSERT ON TrackFiles");
            }

            if (fault == "delete")
            {
                FailOn("DELETE ON TrackFiles WHEN OLD.Id = 2");
            }

            if (fault == "link")
            {
                FailOn("UPDATE OF TrackFileId ON Tracks WHEN NEW.TrackFileId > 0");
            }

            if (fault == "next-album")
            {
                var second = AlbumInput("Second");
                var id = second[0].Item.Album.Id;
                decisions.AddRange(second);
                FailOn($"UPDATE ON AlbumReleases WHEN OLD.AlbumId = {id}");
            }

            var exception = false;
            var imported = 0;
            try
            {
                imported = Subject.Import(decisions, true, null, ImportMode.Move).Count(x => x.Result == ImportResultType.Imported);
            }
            catch (Exception ex) when (ex.ToString().Contains("review fault"))
            {
                exception = true;
            }

            var monitored = _releases.GetReleasesByAlbum(first.Album.Id).Single(x => x.Monitored).Id;
            var linked = _media.GetFilesByAlbum(first.Album.Id).Count;
            var current = Visible(Path.Combine(Library, "First"));
            var hidden = Read(Path.Combine(Library, "First")).Length - current.Length;
            var recycled = Read(Bin).Length;
            var remaining = Read(Path.Combine(Downloads, "First")).Length;
            var old = current.Count(x => x.StartsWith("old"));
            var newer = current.Count(x => x.StartsWith("new"));
            TestContext.WriteLine($"CASE {fault} thrown={exception} imported={imported} monitored={monitored} old={old} new={newer} hidden={hidden} linked={linked} recycled={recycled} download={remaining}");
            if (fault == "control")
            {
                imported.Should().Be(3);
                newer.Should().Be(3);
            }

            linked.Should().Be(3);
            hidden.Should().Be(0);
            if (newer == 3 && (fault == "control" || fault == "next-album"))
            {
                monitored.Should().Be(releaseId);
                recycled.Should().Be(3);
            }
            else
            {
                old.Should().Be(3);
                monitored.Should().Be(oldId);
                remaining.Should().Be(3);
                recycled.Should().Be(0);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void should_keep_a_log_when_its_new_name_would_be_too_long(bool longName)
        {
            var decisions = AlbumInput("First");
            var sourceName = longName ? new string('R', 144) : "Release";
            var log = (longName ? new string('E', 120) : "eac") + ".log";
            var source = Path.Combine(Downloads, sourceName);
            Directory.Move(Path.Combine(Downloads, "First"), source);
            decisions.ForEach(d => d.Item.Path = Path.Combine(source, Path.GetFileName(d.Item.Path)));
            File.WriteAllText(Path.Combine(source, log), "Disc TWO");
            File.WriteAllText(Path.Combine(Library, "First", log), "Disc ONE");
            var config = Mocker.GetMock<IConfigService>();
            config.SetupGet(x => x.ImportExtraFiles).Returns(true);
            config.SetupGet(x => x.ExtraFileExtensions).Returns("log");
            var naming = NamingConfig.Default;
            naming.RenameTracks = true;
            var settings = Mocker.GetMock<INamingConfigService>();
            settings.Setup(x => x.GetConfig()).Returns(naming);
            var records = new OtherExtraFileService(Mocker.Resolve<OtherExtraFileRepository>(), null, _disk, Mocker.Resolve<IRecycleBinProvider>(), TestLogger);
            var manager = new AlbumExtraFileManager(config.Object, settings.Object, Mocker.Resolve<IDiskTransferService>(), _disk, records, TestLogger);
            Mocker.SetConstant<IExtraService>(new ExtraService(_media, Mocker.GetMock<IAlbumService>().Object, _tracks, _disk, config.Object, Array.Empty<IManageExtraFiles>(), manager, TestLogger));
            Mocker.SetConstant<IDiskScanService>(Mocker.Resolve<DiskScanService>());
            Mocker.SetConstant<IImportApprovedTracks>(Subject);
            Mocker.GetMock<IMakeImportDecision>()
                .Setup(x => x.GetImportDecisions(It.IsAny<List<System.IO.Abstractions.IFileInfo>>(), It.IsAny<IdentificationOverrides>(), It.IsAny<ImportDecisionMakerInfo>(), It.IsAny<ImportDecisionMakerConfig>()))
                .Returns(decisions);
            ExceptionVerification.IgnoreErrors();
            ExceptionVerification.IgnoreWarns();
            var results = Mocker.Resolve<DownloadedTracksImportService>().ProcessPath(source, ImportMode.Move, _artist);
            var logs = Directory.GetFiles(TempFolder, "*.log", SearchOption.AllDirectories).Select(File.ReadAllText).Where(x => x.StartsWith("Disc ")).ToList();
            TestContext.WriteLine($"CASE logs long={longName} length={sourceName.Length + 3 + log.Length} imported={results.Count(x => x.Result == ImportResultType.Imported)} downloadExists={Directory.Exists(source)} contents={string.Join(",", logs)}");
            results.Should().HaveCount(3).And.OnlyContain(x => x.Result == ImportResultType.Imported);
            logs.Should().Contain("Disc ONE").And.Contain("Disc TWO");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void should_keep_the_lyrics_of_a_library_file_that_is_matched_anew(bool replace)
        {
            var decisions = AlbumInput("First", true);
            var files = ManualFiles(decisions);
            files.ForEach(f => f.Path = Path.Combine(Library, "First", Path.GetFileName(f.Path)));
            var extras = new LyricFileService(Mocker.Resolve<LyricFileRepository>(), null, _disk, Mocker.Resolve<IRecycleBinProvider>(), TestLogger);
            var entry = new LyricFile
            {
                ArtistId = _artist.Id,
                TrackFileId = _media.GetFileWithPath(files[0].Path).Id,
                AlbumId = files[0].AlbumId,
                RelativePath = Path.Combine("First", "01.lrc"),
                Extension = ".lrc"
            };
            var path = Path.Combine(Library, entry.RelativePath);
            File.WriteAllText(path, "sample sidecar");
            extras.Upsert(entry);
            Mocker.GetMock<IEventAggregator>().Setup(x => x.PublishEvent(It.IsAny<TrackFileDeletedEvent>())).Callback<TrackFileDeletedEvent>(e =>
            {
                _tracks.Handle(e);
                extras.Handle(e);
            });

            ManualImport(files, replace);
            var id = _media.GetFileWithPath(files[0].Path).Id;
            var links = extras.GetFilesByTrackFile(id).Count;
            var recycled = File.Exists(Path.Combine(Bin, "Artist", entry.RelativePath));
            TestContext.WriteLine($"CASE library sidecar replace={replace} audio={File.Exists(files[0].Path)} sidecar={File.Exists(path)} links={links} recycled={recycled}");
            File.Exists(path).Should().BeTrue();
            links.Should().Be(1);
        }

        private List<ManualImportFile> ManualFiles(List<ImportDecision<LocalTrack>> decisions)
        {
            return decisions.Select(d => new ManualImportFile
            {
                ArtistId = _artist.Id,
                AlbumId = d.Item.Album.Id,
                AlbumReleaseId = d.Item.Release.Id,
                Path = d.Item.Path,
                TrackIds = d.Item.Tracks.Select(t => t.Id).ToList(),
                Quality = d.Item.Quality
            }).ToList();
        }

        private void ManualImport(List<ManualImportFile> files, bool replace)
        {
            Mocker.GetMock<IArtistService>().Setup(x => x.GetArtist(_artist.Id)).Returns(_artist);
            Mocker.SetConstant<IImportApprovedTracks>(Subject);
            Mocker.Resolve<ManualImportService>().Execute(new ManualImportCommand
            {
                Files = files,
                ReplaceExistingFiles = replace,
                ImportMode = ImportMode.Move
            });
        }

        // The file of track 3 turns out to be track 1. Whoever ticks "Replace" agrees that track 3 has none afterwards.
        [TestCase(true)]
        [TestCase(false)]
        public void should_let_a_person_match_a_library_file_to_another_track(bool replace)
        {
            var decisions = AlbumInput("First", true);
            var files = ManualFiles(decisions);
            var third = Path.Combine(Library, "First", "03.flac");
            files[0].Path = third;

            ManualImport(files.Take(1).ToList(), replace);

            var linked = _media.GetFilesByAlbum(files[0].AlbumId).SelectMany(x => x.Tracks.Value.Select(t => (t.Id, x.Path))).ToDictionary(x => x.Id, x => x.Path);
            linked.Should().HaveCount(2);
            linked[files[0].TrackIds.Single()].Should().Be(third);
            File.ReadAllText(third).Should().Be("old3");
        }

        [TestCase("replace")]
        [TestCase("in-place")]
        [TestCase("overlap")]
        [TestCase("combine")]
        [TestCase("combine-same")]
        public void should_not_leave_a_track_without_a_file_after_a_manual_import(string scenario)
        {
            var decisions = AlbumInput("First", scenario == "combine-same");
            var album = decisions[0].Item.Album;
            var oldId = album.AlbumReleases.Value.Single(r => r.Monitored).Id;
            var files = ManualFiles(decisions);
            if (scenario == "overlap")
            {
                files[1].TrackIds.Insert(0, files[0].TrackIds.Single());
            }

            if (scenario == "in-place")
            {
                files.ForEach(f => f.Path = Path.Combine(Library, "First", Path.GetFileName(f.Path)));
            }

            var replace = !scenario.StartsWith("combine");
            ExceptionVerification.IgnoreWarns();
            ManualImport(files, replace);
            var visible = Visible(Path.Combine(Library, "First"));
            var remaining = Read(Path.Combine(Downloads, "First"));
            var linked = _media.GetFilesByAlbum(album.Id).SelectMany(t => t.Tracks.Value).Count();
            var monitored = _releases.GetReleasesByAlbum(album.Id).Single(x => x.Monitored).Id;
            var recycled = Read(Bin).Length;
            TestContext.WriteLine($"CASE manual {scenario} files={string.Join(",", visible)} downloads={string.Join(",", remaining)} linked={linked} recycled={recycled} monitored={monitored}");
            linked.Should().Be(3);
            if (scenario == "combine")
            {
                monitored.Should().Be(oldId);
                recycled.Should().Be(0);
            }

            if (scenario == "replace" || scenario == "combine-same")
            {
                visible.Should().Equal("new1", "new2", "new3");
            }

            if (scenario == "in-place")
            {
                visible.Should().Equal("old1", "old2", "old3");
                recycled.Should().Be(0);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void should_not_lose_a_download_whose_place_was_taken(bool reused)
        {
            var decisions = AlbumInput("First");
            var download = decisions.First().Item.Path;
            var interrupted = false;
            Mocker.GetMock<IAudioTagService>().Setup(x => x.WriteTags(It.Is<TrackFile>(f => f.Path.EndsWith("03.flac")), true, It.IsAny<bool>()))
                .Callback(() =>
                {
                    interrupted = true;
                    if (reused)
                    {
                        File.WriteAllText(download, "different delivery");
                    }

                    throw new IOException("review fault");
                });

            ExceptionVerification.IgnoreWarns();
            Subject.Import(decisions, true, null, ImportMode.Move).Should().OnlyContain(x => x.Result == ImportResultType.Skipped);
            interrupted.Should().BeTrue();
            var all = Read(TempFolder);
            TestContext.WriteLine($"CASE source reused={reused} originals={all.Count(x => x.StartsWith("old"))} incoming={all.Count(x => x.StartsWith("new"))} source={File.ReadAllText(download)}");
            all.Should().Contain(new[] { "old1", "old2", "old3", "new1", "new2", "new3" });
            if (reused)
            {
                File.ReadAllText(download).Should().Be("different delivery");
            }
        }

        [Test]
        public void should_only_say_files_were_kept_when_they_were()
        {
            var decisions = AlbumInput("First");
            var sourceFolder = Path.GetDirectoryName(decisions[0].Item.Path);
            Mocker.GetMock<IAudioTagService>().Setup(x => x.WriteTags(It.Is<TrackFile>(f => f.Path.EndsWith("03.flac")), true, It.IsAny<bool>()))
                .Callback(() =>
                {
                    Directory.Move(sourceFolder, sourceFolder + ".gone");
                    throw new IOException("review fault");
                });

            ExceptionVerification.IgnoreWarns();
            ExceptionVerification.IgnoreErrors();
            var results = Subject.Import(decisions, true, null, ImportMode.Move);
            var reported = results.SelectMany(x => x.Errors).Any(e => e.Contains("existing files were kept"));
            var hidden = Read(Library).Count(x => x.StartsWith("old")) - Visible(Path.Combine(Library, "First")).Count(x => x.StartsWith("old"));
            var visibleNew = Visible(Path.Combine(Library, "First")).Count(x => x.StartsWith("new"));
            var linkedNew = _media.GetFilesByAlbum(decisions[0].Item.Album.Id).Count(x => File.Exists(x.Path) && File.ReadAllText(x.Path).StartsWith("new"));
            TestContext.WriteLine($"CASE missing source folder hiddenOld={hidden} visibleNew={visibleNew} linkedToNew={linkedNew} reportedKept={reported}");
            if (reported)
            {
                hidden.Should().Be(0);
                linkedNew.Should().Be(0);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        [Platform("Linux")]
        public void should_keep_the_release_when_the_album_folder_is_read_only(bool inPlace)
        {
            if (!OperatingSystem.IsLinux() || Environment.UserName == "root")
            {
                Assert.Ignore("Requires an unprivileged Linux user for the directory permission check.");
                return;
            }

            var decisions = AlbumInput("First");
            var oldId = decisions[0].Item.Album.AlbumReleases.Value.Single(x => x.Monitored).Id;
            var files = ManualFiles(decisions);
            var albumDir = Path.Combine(Library, "First");
            if (inPlace)
            {
                files.RemoveAt(2);
                files.ForEach(x => x.Path = Path.Combine(albumDir, Path.GetFileName(x.Path)));
            }

            var previousMode = File.GetUnixFileMode(albumDir);
            try
            {
                File.SetUnixFileMode(albumDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                ManualImport(files, true);
            }
            finally
            {
                File.SetUnixFileMode(albumDir, previousMode);
            }

            var monitored = _releases.GetReleasesByAlbum(files[0].AlbumId).Single(x => x.Monitored).Id;
            var linked = _media.GetFilesByAlbum(files[0].AlbumId).Count;
            TestContext.WriteLine($"CASE preparation denied inPlace={inPlace} monitored={monitored} linked={linked} visible={Visible(albumDir).Length}");
            Visible(albumDir).Should().Equal("old1", "old2", "old3");
            linked.Should().Be(3);
            monitored.Should().Be(oldId);
        }

        [TestCase("both")]
        [TestCase("only-first")]
        [TestCase("only-first-auto")]
        [TestCase("first-and-third-auto")]
        public void should_keep_a_file_that_holds_another_track_too(string selection)
        {
            var decisions = AlbumInput("First", true);
            var files = ManualFiles(decisions);
            var release = files[0].AlbumReleaseId;
            var both = selection == "both";
            var second = files[1].TrackIds.Single();
            files[0].TrackIds.Add(second);
            files.RemoveAt(1);
            ManualImport(files, true);
            _tracks.GetTracksByRelease(release).Count(t => t.HasFile).Should().Be(3);
            var original = Path.Combine(Library, "First", "01.flac");
            File.ReadAllText(original).Should().Be("new1");
            if (!both)
            {
                files[0].TrackIds.Remove(second);
            }

            files[0].Path = Path.Combine(Downloads, "First", "separate.flac");
            File.WriteAllText(files[0].Path, "better");

            // Reload the actual monitored release and links after making a two-track file.
            var album = decisions[0].Item.Album;
            album.AlbumReleases = _releases.GetReleasesByAlbum(album.Id);
            var actual = album.AlbumReleases.Value.Single(r => r.Monitored);
            var existing = actual.Tracks.Value.OrderBy(t => t.AbsoluteTrackNumber).ToList();
            existing[0].TrackFileId.Should().Be(existing[1].TrackFileId).And.BePositive();
            if (selection.EndsWith("-auto"))
            {
                var incoming = decisions.Where((x, i) => i == 0 || (i == 2 && selection == "first-and-third-auto")).ToList();
                foreach (var item in incoming.Select(x => x.Item))
                {
                    var number = item.Tracks.Single().AbsoluteTrackNumber;
                    item.Release = actual;
                    item.Tracks = new List<Track> { existing[number - 1] };
                    item.Path = number == 1 ? files[0].Path : Path.Combine(Downloads, "First", "another.flac");
                    File.WriteAllText(item.Path, $"better{number}");
                }

                var locals = incoming.Select(d => d.Item).ToList();
                var mapping = new TrackMapping
                {
                    MBExtra = existing.Except(locals.SelectMany(t => t.Tracks)).ToList(),
                    LocalExtra = new List<LocalTrack>(),
                    Mapping = locals.ToDictionary(t => t, t => Tuple.Create(t.Tracks.Single(), new Distance()))
                };
                var match = new LocalAlbumRelease(locals) { AlbumRelease = actual, TrackMapping = mapping, NewDownload = true };
                var tier = ReleaseMatchTiering.GetTier(locals.Count, mapping, new Distance(), actual, 2);
                var accepted = new NoMissingOrUnmatchedTracksSpecification(TestLogger).IsSatisfiedBy(match, null).Accepted;
                TestContext.WriteLine($"CASE eligibility {selection} tier={tier} noMissingAccepted={accepted}");
                if (accepted && tier == ReleaseMatchTier.FilledByExistingFiles)
                {
                    Subject.Import(incoming, true, null, ImportMode.Move);
                }
            }
            else
            {
                ManualImport(files.Take(1).ToList(), true);
            }

            var linked = _tracks.GetTracksByRelease(release).Count(t => t.HasFile);
            var visible = Visible(Path.Combine(Library, "First"));
            TestContext.WriteLine($"CASE shared selection={selection} files={string.Join(",", visible)} linked={linked} keptShared={File.Exists(original)}");
            linked.Should().Be(3);
            if (!both)
            {
                File.Exists(original).Should().BeTrue();
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void should_keep_all_tracks_linked_when_an_upgrade_fails(bool replace)
        {
            var decisions = AlbumInput("First", true);
            var files = ManualFiles(decisions);
            Mocker.GetMock<IAudioTagService>().Setup(x => x.WriteTags(It.Is<TrackFile>(f => f.Path.EndsWith("03.flac")), true, It.IsAny<bool>()))
                .Throws(new IOException("review fault"));
            ExceptionVerification.IgnoreWarns();
            ManualImport(files, replace);
            var visible = Visible(Path.Combine(Library, "First"));
            var linked = _tracks.GetTracksByRelease(files[0].AlbumReleaseId).Count(t => t.HasFile);
            TestContext.WriteLine($"CASE same release fault replace={replace} files={string.Join(",", visible)} linked={linked} recycled={Read(Bin).Length}");
            linked.Should().Be(3);
            if (replace)
            {
                visible.Should().Equal("old1", "old2", "old3");
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void should_import_over_the_record_of_a_file_that_is_gone(bool stale)
        {
            var decisions = AlbumInput("First");
            var album = decisions[0].Item.Album;
            var oldId = album.AlbumReleases.Value.Single(r => r.Monitored).Id;
            var second = decisions[1].Item;
            var name = "renamed.flac";
            var path = Path.Combine(Library, "First", name);
            File.Move(second.Path, Path.Combine(Downloads, "First", name));
            second.Path = Path.Combine(Downloads, "First", name);
            if (stale)
            {
                // A path previously discovered by a scan, missing on disk since that scan.
                var orphan = Builder<TrackFile>.CreateNew().With(x => x.AlbumId = 0).BuildNew();
                orphan.Path = path;
                orphan.Quality = new QualityModel(Quality.FLAC);
                Db.Insert(orphan);
                File.Exists(path).Should().BeFalse();
                _media.GetFileWithPath(path).Should().NotBeNull();
            }

            var uniqueViolation = false;
            try
            {
                Subject.Import(decisions, true, null, ImportMode.Move);
            }
            catch (Exception ex) when (ex.ToString().Contains("UNIQUE constraint failed: TrackFiles.Path"))
            {
                uniqueViolation = true;
            }

            var id = _releases.GetReleasesByAlbum(album.Id).Single(x => x.Monitored).Id;
            var linked = _tracks.GetTracksByRelease(id).Count(t => t.HasFile);
            var visible = Visible(Path.Combine(Library, "First"));
            var recycled = Read(Bin).Length;
            TestContext.WriteLine($"CASE stale={stale} uniqueViolation={uniqueViolation} files={string.Join(",", visible)} linked={linked} recycled={recycled} monitored={id}");
            linked.Should().Be(3);
            if (id == oldId)
            {
                visible.Should().Equal("old1", "old2", "old3");
                recycled.Should().Be(0);
                Read(Path.Combine(Downloads, "First")).Should().HaveCount(3);
            }
            else
            {
                visible.Should().BeEquivalentTo("new1", "new2", "new3");
                recycled.Should().Be(3);
            }
        }
    }
}
