using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FizzWare.NBuilder;
using FluentAssertions;
using FluentAssertions.Execution;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.Download;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.MediaFiles.TrackImport;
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
    // Random albums, imports and faults on a real database and real files. After each import a few rules have to hold:
    // nothing is lost, a track doesn't lose its file unless somebody asked for it, and an import that fails changes nothing.
    // A failure names its seed: put it in the TestCase below to run only that one.
    [TestFixture]
    [Platform("Linux")]
    public class RandomImportFixture : DbTest<ImportApprovedTracks, TrackFile>
    {
        private static readonly string[] Faults = { "none", "none", "none", "none", "none", "none", "none", "name", "tags", "reused", "gone", "denied", "insert", "delete", "link", "monitor" };

        private string _root;
        private string _library;
        private string _bin;
        private Artist _artist;
        private MediaFileService _media;
        private ReleaseService _releases;
        private TrackService _tracks;

        private string _fault;
        private string _faultyFile;

        [SetUp]
        public void Setup()
        {
            _root = TempFolder;
            _library = Path.Combine(_root, "music", "Artist");
            _bin = Path.Combine(_root, "bin");

            var metadata = Db.Insert(Builder<ArtistMetadata>.CreateNew().BuildNew());
            _artist = Builder<Artist>.CreateNew().With(a => a.ArtistMetadataId = metadata.Id).BuildNew();
            _artist.Path = _library;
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

            Mocker.GetMock<IConfigService>().SetupGet(x => x.RecycleBin).Returns(_bin);
            Mocker.GetMock<IRootFolderService>().Setup(x => x.GetBestRootFolder(It.IsAny<string>())).Returns(new RootFolder { Path = Path.GetDirectoryName(_library) });
            Mocker.GetMock<IImportScript>()
                .Setup(x => x.TryImport(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<LocalTrack>(), It.IsAny<TrackFile>(), It.IsAny<TransferMode>(), It.IsAny<DownloadClientItem>()))
                .Returns(ScriptImportDecision.DeferMove);
            Mocker.GetMock<IBuildFileNames>()
                .Setup(x => x.BuildTrackFilePath(It.IsAny<List<Track>>(), It.IsAny<Artist>(), It.IsAny<Album>(), It.IsAny<TrackFile>(), It.IsAny<string>(), It.IsAny<NamingConfig>(), It.IsAny<List<CustomFormat>>()))
                .Returns((List<Track> t, Artist a, Album b, TrackFile f, string e, NamingConfig n, List<CustomFormat> c) =>
                {
                    if (_fault == "name" && f.Path == _faultyFile)
                    {
                        throw new PathTooLongException("File name too long");
                    }

                    return Path.Combine(_library, b.Title, Path.GetFileName(f.Path));
                });
            Mocker.GetMock<IAudioTagService>()
                .Setup(x => x.WriteTags(It.IsAny<TrackFile>(), true, It.IsAny<bool>()))
                .Callback((TrackFile f, bool n, bool force) =>
                {
                    if (!new[] { "tags", "reused", "gone" }.Contains(_fault) || Path.GetFileName(f.Path) != Path.GetFileName(_faultyFile))
                    {
                        return;
                    }

                    if (_fault == "reused")
                    {
                        // another download arrives under the same names meanwhile
                        foreach (var name in Directory.GetFiles(Path.GetDirectoryName(f.Path), "*.flac").Select(Path.GetFileName))
                        {
                            var path = Path.Combine(Path.GetDirectoryName(_faultyFile), name);

                            // only where a file came from that has been imported
                            if (File.Exists(path) && File.ReadAllText(path) != File.ReadAllText(Path.Combine(Path.GetDirectoryName(f.Path), name)))
                            {
                                continue;
                            }

                            // not into the old one, that may be a hardlink
                            File.Delete(path);
                            File.WriteAllText(path, "another download");
                        }
                    }

                    if (_fault == "gone")
                    {
                        Directory.Move(Path.GetDirectoryName(_faultyFile), Path.GetDirectoryName(_faultyFile) + " gone");
                    }

                    throw new IOException("Can't write tags");
                });

            var disk = Mocker.Resolve<IDiskProvider>(FileSystemType.Actual);
            Mocker.SetConstant(disk);
            Mocker.SetConstant<IDiskTransferService>(Mocker.Resolve<DiskTransferService>());
            Mocker.SetConstant<IRecycleBinProvider>(Mocker.Resolve<RecycleBinProvider>());
            Mocker.SetConstant<IAlbumFolderService>(Mocker.Resolve<AlbumFolderService>());
            Mocker.SetConstant<IMoveTrackFiles>(Mocker.Resolve<TrackFileMovingService>());
            Mocker.SetConstant<IUpgradeMediaFiles>(Mocker.Resolve<UpgradeMediaFileService>());
        }

        [TestCase(1, 100)]
        public void should_keep_the_rules_in_any_import(int firstSeed, int count)
        {
            if (!OperatingSystem.IsLinux() || Environment.UserName == "root")
            {
                Assert.Ignore("Needs a Linux user that permissions apply to");
                return;
            }

            var broken = new List<string>();
            var imported = 0;

            for (var seed = firstSeed; seed < firstSeed + count; seed++)
            {
                using var scope = new AssertionScope();
                var story = "";

                try
                {
                    imported += Run(seed, out story) ? 1 : 0;
                }
                catch (Exception e)
                {
                    broken.Add($"seed {seed} [{story}] threw {e}");
                }

                broken.AddRange(scope.Discard().Select(x => $"seed {seed} [{story}] {x}"));
            }

            TestContext.WriteLine($"{count} imports, {imported} of them brought something, {broken.Count} broken rules");
            broken.ForEach(TestContext.WriteLine);
            ExceptionVerification.IgnoreWarns();
            ExceptionVerification.IgnoreErrors();

            broken.Should().BeEmpty();
            imported.Should().BeInRange(count / 4, count - (count / 4), "the mix should have both");
        }

        private bool Run(int seed, out string story)
        {
            var random = new Random(seed);
            bool Chance(int percent) => random.Next(100) < percent;

            // the album as it is
            var title = $"Album {seed}";
            var folder = Path.Combine(_library, title);
            var downloads = Path.Combine(_root, "downloads", title);
            Directory.CreateDirectory(folder);
            Directory.CreateDirectory(downloads);

            // keeps the folder when the import takes everything back
            File.WriteAllText(Path.Combine(folder, "cover.jpg"), "cover");

            var album = Builder<Album>.CreateNew().With(a => a.ArtistMetadataId = _artist.ArtistMetadataId).BuildNew();
            album.Artist = _artist;
            album.Title = title;
            album.ForeignAlbumId = Guid.NewGuid().ToString();
            Db.Insert(album);
            Mocker.GetMock<IAlbumService>().Setup(x => x.GetAlbum(album.Id)).Returns(album);

            var releases = Builder<AlbumRelease>.CreateListOfSize(2).All().With(x => x.AlbumId = album.Id).BuildListOfNew().ToList();

            for (var i = 0; i < 2; i++)
            {
                releases[i].Monitored = i == 0;
                releases[i].ForeignReleaseId = Guid.NewGuid().ToString();
                releases[i].Album = album;
            }

            Db.InsertMany(releases);

            foreach (var release in releases)
            {
                var tracks = Builder<Track>.CreateListOfSize(random.Next(1, 5)).All().With(x => x.AlbumReleaseId = release.Id).With(x => x.TrackFileId = 0).BuildListOfNew().ToList();

                for (var i = 0; i < tracks.Count; i++)
                {
                    tracks[i].ForeignTrackId = Guid.NewGuid().ToString();
                    tracks[i].AbsoluteTrackNumber = i + 1;
                }

                TrackFile previous = null;

                foreach (var track in release.Monitored ? tracks : new List<Track>())
                {
                    if (previous == null || !Chance(20))
                    {
                        previous = Chance(15) ? null : GivenFile(album, Path.Combine(folder, $"0{track.AbsoluteTrackNumber}.flac"), $"old {seed} {track.AbsoluteTrackNumber}");
                    }

                    track.TrackFileId = previous?.Id ?? 0;
                }

                Db.InsertMany(tracks);
                release.TrackCount = tracks.Count;
            }

            // what comes in
            var target = releases[random.Next(2)];
            var targetTracks = _tracks.GetTracksByRelease(target.Id).OrderBy(x => x.AbsoluteTrackNumber).ToList();
            var libraryFiles = Directory.GetFiles(folder, "*.flac").ToList();
            var replace = Chance(65);
            var confirmed = replace && Chance(40);
            var inPlace = Chance(25);
            var content = new Dictionary<LocalTrack, string>();

            for (var i = 0; i < targetTracks.Count; i++)
            {
                if (Chance(15))
                {
                    continue;
                }

                // now and then the download holds a file of the other release as well
                var stray = content.Any() && Chance(4);
                var release = stray ? releases.Single(x => x != target) : target;
                var chosen = stray ? _tracks.GetTracksByRelease(release.Id).Take(1).ToList() : targetTracks.Skip(i).Take(Chance(15) ? 2 : 1).ToList();
                var existing = inPlace && libraryFiles.Any() && Chance(60);
                var path = Path.Combine(downloads, Chance(60) ? $"0{i + 1}.flac" : $"new 0{i + 1}.flac");

                if (existing)
                {
                    path = libraryFiles[random.Next(libraryFiles.Count)];
                    libraryFiles.Remove(path);
                }
                else
                {
                    File.WriteAllText(path, $"new {seed} {i + 1}");
                }

                content.Add(new LocalTrack
                {
                    Path = path,
                    ExistingFile = existing,
                    Album = album,
                    Artist = _artist,
                    Release = _releases.GetRelease(release.Id),
                    Quality = new QualityModel(Quality.FLAC),
                    FileTrackInfo = new ParsedTrackInfo(),
                    Size = random.Next(3),
                    ReplaceConfirmed = confirmed,
                    Tracks = _tracks.GetTracks(chosen.Select(x => x.Id))
                }, File.ReadAllText(path));

                // two tracks in one file: usually the second one is then not chosen again
                i += chosen.Count > 1 && !Chance(25) ? 1 : 0;
            }

            album.AlbumReleases = _releases.GetReleasesByAlbum(album.Id);

            if (Chance(15) && content.Any())
            {
                var gone = Path.Combine(folder, Path.GetFileName(content.Keys.First().Path));

                if (!File.Exists(gone))
                {
                    GivenRow(Chance(50) ? album.Id : 0, gone);
                }
            }

            var mode = Chance(50) ? ImportMode.Move : ImportMode.Copy;
            var hardlinks = Chance(50);
            Mocker.GetMock<IConfigService>().SetupGet(x => x.CopyUsingHardlinks).Returns(hardlinks);

            _fault = Faults[random.Next(Faults.Length)];
            _faultyFile = content.Keys.Where(x => !x.ExistingFile).Select(x => x.Path).OrderBy(x => random.Next()).FirstOrDefault();

            story = $"{(target.Monitored ? "same" : "other")} release, replace={replace} confirmed={confirmed} {mode} hardlinks={hardlinks} fault={_fault}, " +
                    $"was {string.Join(" ", _tracks.GetTracksByRelease(releases[0].Id).Select(x => $"{x.AbsoluteTrackNumber}:{x.TrackFileId}"))}, " +
                    $"brings {string.Join(" ", content.Keys.Select(x => $"{(x.ExistingFile ? "library " : "")}{Path.GetFileName(x.Path)}>{string.Join("+", x.Tracks.Select(t => t.AbsoluteTrackNumber))}"))} of {targetTracks.Count}";

            var before = Snapshot(album, folder);
            var linkedBefore = Linked(album).Count;
            var everything = AllContent(title);

            GivenDatabaseFault(album);
            List<ImportResult> results;
            var writable = File.GetUnixFileMode(folder);

            try
            {
                if (_fault == "denied")
                {
                    File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                }

                results = Subject.Import(content.Keys.Select(x => new ImportDecision<LocalTrack>(x)).ToList(), replace, null, mode);
            }
            finally
            {
                File.SetUnixFileMode(folder, writable);
                Sql("DROP TRIGGER IF EXISTS import_failure");
            }

            // the rules
            var landed = results.Where(x => x.Result == ImportResultType.Imported).Select(x => x.ImportDecision.Item).ToList();
            var linked = Linked(album);

            results.Should().HaveCount(content.Count, "every file gets one answer");
            everything.Except(AllContent(title)).Should().BeEmpty("nothing may be lost");
            Directory.GetDirectories(_library, ".*", SearchOption.AllDirectories).Should().BeEmpty("nothing stays hidden");
            _releases.GetReleasesByAlbum(album.Id).Count(x => x.Monitored).Should().Be(1);

            foreach (var file in Directory.GetFiles(folder, "*.flac"))
            {
                _media.GetFileWithPath(file).Should().NotBeNull($"{Path.GetFileName(file)} is in the library, so in the database");
            }

            foreach (var file in linked.Values.Distinct())
            {
                File.Exists(file).Should().BeTrue($"{file} is linked");
            }

            if (!confirmed && !(content.Keys.All(x => x.ExistingFile) && !replace))
            {
                linked.Count.Should().BeGreaterOrEqualTo(linkedBefore, "nobody agreed to fewer tracks");
            }

            if (!landed.Any())
            {
                Snapshot(album, folder).Should().Equal(before, "an import that brings nothing changes nothing");
            }

            foreach (var item in landed.Where(x => !x.ExistingFile || x.Release.Id == target.Id))
            {
                foreach (var track in item.Tracks)
                {
                    linked.Should().ContainKey(track.Id, $"{Path.GetFileName(item.Path)} was imported");
                    File.ReadAllText(linked.GetValueOrDefault(track.Id) ?? "/dev/null").Should().Be(content[item]);
                }
            }

            return landed.Any();
        }

        private TrackFile GivenFile(Album album, string path, string text)
        {
            File.WriteAllText(path, text);

            return GivenRow(album.Id, path);
        }

        private TrackFile GivenRow(int albumId, string path)
        {
            var file = Builder<TrackFile>.CreateNew().With(x => x.AlbumId = albumId).With(x => x.Path = path).With(x => x.Quality = new QualityModel(Quality.FLAC)).BuildNew();

            return Db.Insert(file);
        }

        private void GivenDatabaseFault(Album album)
        {
            var change = _fault switch
            {
                "insert" => "INSERT ON TrackFiles",
                "delete" => "DELETE ON TrackFiles",
                "link" => "UPDATE OF TrackFileId ON Tracks WHEN NEW.TrackFileId > 0",
                "monitor" => $"UPDATE ON AlbumReleases WHEN OLD.AlbumId = {album.Id}",
                _ => null
            };

            if (change != null)
            {
                Sql($"CREATE TRIGGER import_failure BEFORE {change} BEGIN SELECT RAISE(ABORT, 'Fault'); END");
            }
        }

        private void Sql(string text)
        {
            using var connection = Db.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = text;
            command.ExecuteNonQuery();
        }

        // track -> path, for the monitored release
        private Dictionary<int, string> Linked(Album album)
        {
            return _media.GetFilesByAlbum(album.Id).SelectMany(x => x.Tracks.Value.Select(t => (t.Id, x.Path))).ToDictionary(x => x.Id, x => x.Path);
        }

        private List<string> Snapshot(Album album, string folder)
        {
            var releases = _releases.GetReleasesByAlbum(album.Id);

            return Directory.GetFiles(folder, "*", SearchOption.AllDirectories).OrderBy(x => x).Select(x => $"{x} {File.ReadAllText(x)}")
                .Concat(releases.OrderBy(x => x.Id).Select(x => $"release {x.Id} {x.Monitored}"))
                .Concat(releases.SelectMany(x => _tracks.GetTracksByRelease(x.Id)).OrderBy(x => x.Id).Select(x => $"track {x.Id} {x.TrackFileId}"))
                .Concat(_media.GetFilesWithBasePath(folder).OrderBy(x => x.Id).Select(x => $"row {x.Id} {x.AlbumId} {x.Path}"))
                .ToList();
        }

        // in the library, the downloads or the recycle bin
        private List<string> AllContent(string title)
        {
            return Directory.GetDirectories(_root, $"{title}*", SearchOption.AllDirectories)
                .Where(x => Path.GetFileName(x) == title || Path.GetFileName(x) == $"{title} gone")
                .SelectMany(x => Directory.GetFiles(x, "*.flac", SearchOption.AllDirectories))
                .Select(File.ReadAllText)
                .Distinct()
                .ToList();
        }
    }
}
