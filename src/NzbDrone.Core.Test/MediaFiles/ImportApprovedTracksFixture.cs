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
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.Download;
using NzbDrone.Core.Extras;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.MediaFiles.TrackImport;
using NzbDrone.Core.MediaFiles.TrackImport.Identification;
using NzbDrone.Core.MediaFiles.TrackImport.Specifications;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Test.Common;

namespace NzbDrone.Core.Test.MediaFiles
{
    [TestFixture]
    public class ImportApprovedTracksFixture : CoreTest<ImportApprovedTracks>
    {
        private List<ImportDecision<LocalTrack>> _rejectedDecisions;
        private List<ImportDecision<LocalTrack>> _approvedDecisions;

        private DownloadClientItem _downloadClientItem;
        private DownloadClientItemClientInfo _clientInfo;

        [SetUp]
        public void Setup()
        {
            _rejectedDecisions = new List<ImportDecision<LocalTrack>>();
            _approvedDecisions = new List<ImportDecision<LocalTrack>>();

            var artist = Builder<Artist>.CreateNew()
                                        .With(e => e.QualityProfile = new QualityProfile { Items = Qualities.QualityFixture.GetDefaultQualities() })
                                        .With(s => s.Path = @"C:\Test\Music\Alien Ant Farm".AsOsAgnostic())
                                        .Build();

            var album = Builder<Album>.CreateNew()
                .With(e => e.Artist = artist)
                .Build();

            var release = Builder<AlbumRelease>.CreateNew()
                .With(e => e.AlbumId = album.Id)
                .With(e => e.Monitored = true)
                .Build();

            album.AlbumReleases = new List<AlbumRelease> { release };

            var tracks = Builder<Track>.CreateListOfSize(5)
                                           .Build();

            _rejectedDecisions.Add(new ImportDecision<LocalTrack>(new LocalTrack(), new Rejection("Rejected!")));
            _rejectedDecisions.Add(new ImportDecision<LocalTrack>(new LocalTrack(), new Rejection("Rejected!")));
            _rejectedDecisions.Add(new ImportDecision<LocalTrack>(new LocalTrack(), new Rejection("Rejected!")));

            foreach (var track in tracks)
            {
                _approvedDecisions.Add(new ImportDecision<LocalTrack>(
                                           new LocalTrack
                                           {
                                               Artist = artist,
                                               Album = album,
                                               Release = release,
                                               Tracks = new List<Track> { track },
                                               Path = Path.Combine(artist.Path, "Alien Ant Farm - 01 - Pilot.mp3"),
                                               Quality = new QualityModel(Quality.MP3_256),
                                               FileTrackInfo = new ParsedTrackInfo
                                               {
                                                   ReleaseGroup = "DRONE"
                                               }
                                           }));
            }

            Mocker.GetMock<IUpgradeMediaFiles>()
                  .Setup(s => s.UpgradeTrackFile(It.IsAny<TrackFile>(), It.IsAny<LocalTrack>(), It.IsAny<bool>()))
                  .Returns(new TrackFileMoveResult());

            _clientInfo = Builder<DownloadClientItemClientInfo>.CreateNew().Build();
            _downloadClientItem = Builder<DownloadClientItem>.CreateNew().With(x => x.DownloadClientInfo = _clientInfo).Build();

            Mocker.GetMock<IMediaFileService>()
                .Setup(s => s.GetFilesByAlbum(It.IsAny<int>()))
                .Returns(new List<TrackFile>());

            Mocker.GetMock<ITrackService>()
                .Setup(s => s.GetTracksByRelease(It.IsAny<int>()))
                .Returns((int id) => album.AlbumReleases.Value.FirstOrDefault(r => r.Id == id)?.Tracks?.Value ?? new List<Track>());
        }

        private void VerifyReplaced(params TrackFile[] files)
        {
            Mocker.GetMock<IMediaFileService>()
                .Verify(v => v.CommitImport(It.IsAny<AlbumRelease>(), It.Is<List<TrackFile>>(r => r.OrderBy(x => x.Id).SequenceEqual(files)), It.Is<List<TrackFile>>(i => i.Any()), It.IsAny<int>()), Times.Once());
        }

        [TestCase(9, 10, 10)]
        [TestCase(9, 9, 10)]
        [TestCase(10, 10, 10)]
        public void should_not_remove_more_files_than_an_import_brings(int releaseTracks, int files, int existing)
        {
            var seed = _approvedDecisions.First().Item;
            var artist = seed.Artist;
            artist.Name = "The Example";
            artist.QualityProfileId = 1;
            var album = seed.Album;
            album.Title = "Past Days";
            album.AnyReleaseOk = true;
            album.ArtistMetadata = new ArtistMetadata { Name = artist.Name, ForeignArtistId = Guid.NewGuid().ToString() };
            var current = seed.Release;
            current.TrackCount = existing;
            current.Id = 1;
            current.Album = album;
            var oldFiles = Enumerable.Range(1, existing).Select(i => new TrackFile { Id = 100 + i, Path = Path.Combine(artist.Path, "Album", i + ".mp3"), AlbumId = album.Id, Quality = new QualityModel(Quality.MP3_256) }).ToList();
            current.Tracks = oldFiles.Select(f => new Track { Id = f.Id, TrackFileId = f.Id, TrackFile = f }).ToList();
            var newer = new AlbumRelease { Id = 2, Title = album.Title, ForeignReleaseId = Guid.NewGuid().ToString(), TrackCount = releaseTracks, AlbumId = album.Id, Album = album, Tracks = Enumerable.Range(1, releaseTracks).Select(id => new Track { Id = id, Title = "Song " + id, AbsoluteTrackNumber = id, MediumNumber = 1, Duration = 180000 }).ToList() };
            newer.Media = new List<Medium> { new Medium { Format = "Digital Media", Number = 1 } };
            album.AlbumReleases = new List<AlbumRelease> { current, newer };
            var sources = new List<System.IO.Abstractions.IFileInfo>();
            var tags = Mocker.GetMock<IAudioTagService>();
            for (var n = 1; n <= files; n++)
            {
                var name = n > releaseTracks ? "Bonus" : "Song " + n;
                var path = Path.Combine("/downloads/incoming/", name + ".flac");
                var source = new Mock<System.IO.Abstractions.IFileInfo>();
                source.SetupGet(x => x.FullName).Returns(path);
                source.SetupGet(x => x.Length).Returns(20000000L);
                sources.Add(source.Object);
                tags.Setup(x => x.ReadTags(path)).Returns(new ParsedTrackInfo { ArtistTitle = artist.Name, AlbumTitle = album.Title, Title = name, CleanTitle = name, ReleaseMBId = newer.ForeignReleaseId, TrackNumbers = new[] { n }, DiscCount = 1, DiscNumber = 1, Duration = TimeSpan.FromSeconds(180) });
            }

            var disk = Mocker.GetMock<IDiskProvider>();
            disk.Setup(x => x.GetParentFolder(It.IsAny<string>())).Returns((string p) => Path.GetDirectoryName(p));
            disk.Setup(x => x.FileExists(It.IsAny<string>())).Returns(true);
            var roots = Mocker.GetMock<NzbDrone.Core.RootFolders.IRootFolderService>();
            roots.Setup(x => x.GetBestRootFolder(artist.Path)).Returns(new NzbDrone.Core.RootFolders.RootFolder { Path = Path.GetDirectoryName(artist.Path) });
            var media = Mocker.GetMock<IMediaFileService>();
            media.Setup(x => x.GetFilesByAlbum(album.Id)).Returns(oldFiles);
            media.Setup(x => x.FilterUnchangedFiles(sources, FilterFilesType.None)).Returns(sources);
            var tracks = Mocker.GetMock<ITrackService>();
            tracks.Setup(x => x.GetTracksByReleases(It.IsAny<List<int>>())).Returns(new List<Track>());
            var releases = Mocker.GetMock<IReleaseService>();
            releases.Setup(x => x.GetReleaseByForeignReleaseId(newer.ForeignReleaseId, true)).Returns(newer);
            releases.Setup(x => x.SetMonitored(newer)).Returns(new List<AlbumRelease> { newer });
            var conf = Mocker.GetMock<NzbDrone.Core.Configuration.IConfigService>();
            conf.SetupGet(x => x.AllowFingerprinting).Returns(NzbDrone.Core.Configuration.AllowFingerprinting.Never);
            conf.SetupGet(x => x.DownloadClientWorkingFolders).Returns("_UNPACK_|_FAILED_");
            var augment = Mocker.GetMock<NzbDrone.Core.MediaFiles.TrackImport.Aggregation.IAugmentingService>();
            augment.Setup(x => x.Augment(It.IsAny<LocalTrack>(), true)).Returns((LocalTrack t, bool _) =>
            {
                t.Quality = new QualityModel(Quality.FLAC);
                return t;
            });
            var candidates = new CandidateService(null, null, null, releases.Object, media.Object, TestLogger);
            var identify = new IdentificationService(tracks.Object, new TrackGroupingService(), null, tags.Object, augment.Object, candidates, conf.Object, TestLogger);
            var albumSpecs = new IImportDecisionEngineSpecification<LocalAlbumRelease>[]
            {
                new NoMissingOrUnmatchedTracksSpecification(TestLogger),
                new MoreTracksSpecification(TestLogger),
                new CloseAlbumMatchSpecification(TestLogger),
                new AlbumUpgradeSpecification(TestLogger),
                new ReleaseWantedSpecification(TestLogger),
                new AlreadyImportedSpecification(null, TestLogger),
                new ArtistPathInRootFolderSpecification(roots.Object, TestLogger)
            };
            var trackSpecs = new IImportDecisionEngineSpecification<LocalTrack>[]
            {
                new CloseTrackMatchSpecification(TestLogger),
                new UpgradeSpecification(conf.Object, null, TestLogger),
                new FreeSpaceSpecification(disk.Object, conf.Object, TestLogger),
                new NotUnpackingSpecification(disk.Object, conf.Object, TestLogger),
                new SameTracksImportSpecification(new NzbDrone.Core.DecisionEngine.Specifications.SameTracksSpecification(tracks.Object), TestLogger)
            };
            var maker = new ImportDecisionMaker(trackSpecs, albumSpecs, media.Object, tags.Object, augment.Object, identify, roots.Object, null, TestLogger);
            var decisions = maker.GetImportDecisions(sources, new IdentificationOverrides { Artist = artist }, null, new ImportDecisionMakerConfig { NewDownload = true, Filter = FilterFilesType.None, SingleRelease = false, IncludeExisting = false, AddNewArtists = false });
            var results = Subject.Import(decisions, true);
            var imported = results.Count(r => r.Result == ImportResultType.Imported);
            var deleted = media.Invocations.Count(x => x.Method.Name == "Delete");
            var recycled = Mocker.GetMock<IRecycleBinProvider>().Invocations.Count(x => x.Method.Name == "DeleteFile");
            decisions.Should().HaveCount(files);
            if (releaseTracks == existing)
            {
                imported.Should().Be(existing);
            }

            if (files == releaseTracks && releaseTracks < existing)
            {
                imported.Should().Be(0);
            }

            deleted.Should().BeLessOrEqualTo(imported);
        }

        [Test]
        public void should_not_count_an_unmatched_file_as_a_replacement()
        {
            var sample = _approvedDecisions.First().Item;
            var album = sample.Album;
            album.AnyReleaseOk = true;
            var current = sample.Release;
            current.TrackCount = 10;
            current.Id = 1;
            var oldFiles = Enumerable.Range(1, 10).Select(i => new TrackFile { Id = 100 + i, Path = Path.Combine(sample.Artist.Path, "Old", i + ".mp3"), AlbumId = album.Id, Quality = new QualityModel(Quality.MP3_256) }).ToList();
            current.Tracks = oldFiles.Select(f => new Track { Id = f.Id, TrackFileId = f.Id, TrackFile = f }).ToList();
            var other = new AlbumRelease { Id = 2, TrackCount = 9, AlbumId = album.Id, Album = album, Tracks = Enumerable.Range(1, 9).Select(id => new Track { Id = id, AbsoluteTrackNumber = id }).ToList() };
            album.AlbumReleases = new List<AlbumRelease> { current, other };
            var local = Enumerable.Range(1, 10).Select(n => new LocalTrack { Artist = sample.Artist, Album = album, Release = other, Quality = new QualityModel(Quality.FLAC), FileTrackInfo = new ParsedTrackInfo(), Path = Path.Combine(sample.Artist.Path, "New", n + ".flac"), Tracks = new List<Track>() }).ToList();
            var dist = new Distance();
            dist.Add("artist", 0.0);
            dist.Add("album", 0.0);
            dist.Add("unmatched_tracks", 1.0);
            var map = new TrackMapping { LocalExtra = local.Skip(9).ToList(), MBExtra = new List<Track>() };
            for (var i = 0; i < 9; i++)
            {
                var matchDist = new Distance();
                matchDist.Add("track_title", 0.0);
                dist.Add("tracks", 0.0);
                map.Mapping[local[i]] = Tuple.Create(other.Tracks.Value[i], matchDist);
            }

            var incoming = new LocalAlbumRelease(local) { AlbumRelease = other, TrackMapping = map, Distance = dist, NewDownload = true, ExistingTracks = new List<LocalTrack>() };
            incoming.PopulateMatch();
            var tier = ReleaseMatchTiering.GetTier(incoming.TrackCount, map, dist, other, 10);
            tier.Should().Be(ReleaseMatchTier.DropsExistingTracks);
            var checks = new Decision[]
            {
                new NoMissingOrUnmatchedTracksSpecification(TestLogger).IsSatisfiedBy(incoming, null),
                new MoreTracksSpecification(TestLogger).IsSatisfiedBy(incoming, null),
                new CloseAlbumMatchSpecification(TestLogger).IsSatisfiedBy(incoming, null),
                new AlbumUpgradeSpecification(TestLogger).IsSatisfiedBy(incoming, null),
                new ReleaseWantedSpecification(TestLogger).IsSatisfiedBy(incoming, null)
            };
            if (checks.Any(x => !x.Accepted))
            {
                return;
            }

            Mocker.GetMock<IDiskProvider>().Setup(x => x.GetParentFolder(It.IsAny<string>())).Returns((string p) => Path.GetDirectoryName(p));
            Mocker.GetMock<IDiskProvider>().Setup(x => x.FileExists(It.IsAny<string>())).Returns(true);
            Mocker.GetMock<IMediaFileService>().Setup(s => s.GetFilesByAlbum(album.Id)).Returns(oldFiles);
            var decisions = incoming.LocalTracks.Select(l => l.Tracks.Count > 0 ? new ImportDecision<LocalTrack>(l) : new ImportDecision<LocalTrack>(l, new Rejection("Not on matched release"))).ToList();
            var results = Subject.Import(decisions, true);
            var imported = results.Count(r => r.Result == ImportResultType.Imported);
            var deleted = Mocker.GetMock<IMediaFileService>().Invocations.Count(x => x.Method.Name == "Delete");
            deleted.Should().BeLessOrEqualTo(imported);
        }

        [Test]
        public void should_import_album_extras_next_to_the_new_files()
        {
            var one = _approvedDecisions.First();
            var track = one.Item.Tracks.Single();
            var oldPath = Path.Combine(one.Item.Artist.Path, "Old-Edition", "a.mp3");
            var newPath = Path.Combine(one.Item.Artist.Path, "Upgraded-Edition", "a.flac");
            track.TrackFileId = 111;
            track.TrackFile = new TrackFile { Id = 111, Path = oldPath, Quality = new QualityModel(Quality.MP3_256) };
            one.Item.Quality = new QualityModel(Quality.FLAC);
            one.Item.Release.Tracks = one.Item.Tracks;
            var spec = new UpgradeSpecification(Mocker.GetMock<NzbDrone.Core.Configuration.IConfigService>().Object, null, TestLogger);
            spec.IsSatisfiedBy(one.Item, null).Accepted.Should().BeTrue();
            Mocker.GetMock<IAlbumService>().Setup(s => s.GetAlbum(one.Item.Album.Id)).Returns(one.Item.Album);
            Mocker.GetMock<IUpgradeMediaFiles>().Setup(s => s.UpgradeTrackFile(It.IsAny<TrackFile>(), one.Item, It.IsAny<bool>()))
                .Returns((TrackFile f, LocalTrack lt, bool copy) =>
                {
                    f.Path = newPath;
                    return new TrackFileMoveResult { TrackFile = f };
                });
            Mocker.GetMock<IMediaFileService>().Setup(s => s.CommitImport(one.Item.Release, It.IsAny<List<TrackFile>>(), It.IsAny<List<TrackFile>>(), 1))
                .Callback((AlbumRelease release, List<TrackFile> replaced, List<TrackFile> files, int tracks) => files.Single().Id = 222);
            string seen = null;
            Mocker.GetMock<IExtraService>().Setup(s => s.ImportAlbumExtras(It.IsAny<List<ImportDecision<LocalTrack>>>())).Callback((List<ImportDecision<LocalTrack>> tracks) => seen = tracks.Single().Item.Tracks.Single().TrackFile?.Value?.Path);
            Subject.Import(new List<ImportDecision<LocalTrack>> { one }, true).Single().Result.Should().Be(ImportResultType.Imported);
            track.TrackFileId.Should().Be(222);
            seen.Should().Be(newPath);
        }

        [TestCase("none")]
        [TestCase("plan")]
        [TestCase("move")]
        public void should_keep_the_old_files_when_a_release_switch_fails(string fault)
        {
            const int existing = 10;
            const int files = 10;
            const int releaseTracks = 10;
            var seed = _approvedDecisions.First().Item;
            var artist = seed.Artist;
            artist.Name = "The Example";
            artist.QualityProfileId = 1;
            var album = seed.Album;
            album.Title = "Past Days";
            album.AnyReleaseOk = true;
            album.ArtistMetadata = new ArtistMetadata { Name = artist.Name, ForeignArtistId = Guid.NewGuid().ToString() };
            var current = seed.Release;
            current.TrackCount = existing;
            current.Id = 1;
            current.Album = album;
            var oldFiles = Enumerable.Range(1, existing).Select(i => new TrackFile { Id = 100 + i, Path = Path.Combine(artist.Path, "Album", i + ".mp3"), AlbumId = album.Id, Quality = new QualityModel(Quality.MP3_256) }).ToList();
            current.Tracks = oldFiles.Select(f => new Track { Id = f.Id, TrackFileId = f.Id, TrackFile = f }).ToList();
            var newer = new AlbumRelease { Id = 2, Title = album.Title, ForeignReleaseId = Guid.NewGuid().ToString(), TrackCount = releaseTracks, AlbumId = album.Id, Album = album, Tracks = Enumerable.Range(1, releaseTracks).Select(id => new Track { Id = id, Title = "Song " + id, AbsoluteTrackNumber = id, MediumNumber = 1, Duration = 180000 }).ToList() };
            newer.Media = new List<Medium> { new Medium { Format = "Digital Media", Number = 1 } };
            album.AlbumReleases = new List<AlbumRelease> { current, newer };
            var sources = new List<System.IO.Abstractions.IFileInfo>();
            var tags = Mocker.GetMock<IAudioTagService>();
            for (var n = 1; n <= files; n++)
            {
                var name = n > releaseTracks ? "Bonus" : "Song " + n;
                var path = Path.Combine("/downloads/incoming/", name + ".flac");
                var source = new Mock<System.IO.Abstractions.IFileInfo>();
                source.SetupGet(x => x.FullName).Returns(path);
                source.SetupGet(x => x.Length).Returns(20000000L);
                sources.Add(source.Object);
                tags.Setup(x => x.ReadTags(path)).Returns(new ParsedTrackInfo { ArtistTitle = artist.Name, AlbumTitle = album.Title, Title = name, CleanTitle = name, ReleaseMBId = newer.ForeignReleaseId, TrackNumbers = new[] { n }, DiscCount = 1, DiscNumber = 1, Duration = TimeSpan.FromSeconds(180) });
            }

            var disk = Mocker.GetMock<IDiskProvider>();
            disk.Setup(x => x.GetParentFolder(It.IsAny<string>())).Returns((string p) => Path.GetDirectoryName(p));
            disk.Setup(x => x.FileExists(It.IsAny<string>())).Returns(true);
            var roots = Mocker.GetMock<NzbDrone.Core.RootFolders.IRootFolderService>();
            roots.Setup(x => x.GetBestRootFolder(artist.Path)).Returns(new NzbDrone.Core.RootFolders.RootFolder { Path = Path.GetDirectoryName(artist.Path) });
            var media = Mocker.GetMock<IMediaFileService>();
            media.Setup(x => x.GetFilesByAlbum(album.Id)).Returns(oldFiles);
            media.Setup(x => x.FilterUnchangedFiles(sources, FilterFilesType.None)).Returns(sources);
            var tracks = Mocker.GetMock<ITrackService>();
            tracks.Setup(x => x.GetTracksByReleases(It.IsAny<List<int>>())).Returns(new List<Track>());
            var releases = Mocker.GetMock<IReleaseService>();
            releases.Setup(x => x.GetReleaseByForeignReleaseId(newer.ForeignReleaseId, true)).Returns(newer);
            releases.Setup(x => x.SetMonitored(newer)).Returns(new List<AlbumRelease> { newer });
            var conf = Mocker.GetMock<NzbDrone.Core.Configuration.IConfigService>();
            conf.SetupGet(x => x.AllowFingerprinting).Returns(NzbDrone.Core.Configuration.AllowFingerprinting.Never);
            conf.SetupGet(x => x.DownloadClientWorkingFolders).Returns("_UNPACK_|_FAILED_");
            var augment = Mocker.GetMock<NzbDrone.Core.MediaFiles.TrackImport.Aggregation.IAugmentingService>();
            augment.Setup(x => x.Augment(It.IsAny<LocalTrack>(), true)).Returns((LocalTrack t, bool _) =>
            {
                t.Quality = new QualityModel(Quality.FLAC);
                return t;
            });
            var candidates = new CandidateService(null, null, null, releases.Object, media.Object, TestLogger);
            var identify = new IdentificationService(tracks.Object, new TrackGroupingService(), null, tags.Object, augment.Object, candidates, conf.Object, TestLogger);
            var albumSpecs = new IImportDecisionEngineSpecification<LocalAlbumRelease>[]
            {
                new NoMissingOrUnmatchedTracksSpecification(TestLogger),
                new MoreTracksSpecification(TestLogger),
                new CloseAlbumMatchSpecification(TestLogger),
                new AlbumUpgradeSpecification(TestLogger),
                new ReleaseWantedSpecification(TestLogger),
                new AlreadyImportedSpecification(null, TestLogger),
                new ArtistPathInRootFolderSpecification(roots.Object, TestLogger)
            };
            var trackSpecs = new IImportDecisionEngineSpecification<LocalTrack>[]
            {
                new CloseTrackMatchSpecification(TestLogger),
                new UpgradeSpecification(conf.Object, null, TestLogger),
                new FreeSpaceSpecification(disk.Object, conf.Object, TestLogger),
                new NotUnpackingSpecification(disk.Object, conf.Object, TestLogger),
                new SameTracksImportSpecification(new NzbDrone.Core.DecisionEngine.Specifications.SameTracksSpecification(tracks.Object), TestLogger)
            };
            var maker = new ImportDecisionMaker(trackSpecs, albumSpecs, media.Object, tags.Object, augment.Object, identify, roots.Object, null, TestLogger);
            var decisions = maker.GetImportDecisions(sources, new IdentificationOverrides { Artist = artist }, null, new ImportDecisionMakerConfig { NewDownload = true, Filter = FilterFilesType.None, SingleRelease = false, IncludeExisting = false, AddNewArtists = false });
            decisions.Count(d => d.Approved).Should().Be(10);
            if (fault == "plan")
            {
                Mocker.GetMock<IAlbumFolderService>().Setup(s => s.GetNewFolder(It.IsAny<List<LocalTrack>>())).Throws(new IOException("Path planning failed"));
            }

            if (fault == "move")
            {
                var failed = decisions.Last().Item;
                Mocker.GetMock<IUpgradeMediaFiles>().Setup(s => s.UpgradeTrackFile(It.IsAny<TrackFile>(), failed, It.IsAny<bool>()))
                    .Throws(new PathTooLongException("File name too long"));
            }

            var imported = 0;
            try
            {
                imported = Subject.Import(decisions, true).Count(r => r.Result == ImportResultType.Imported);
            }
            catch (IOException ex) when (fault == "plan" && ex.Message == "Path planning failed")
            {
                TestContext.WriteLine("Path planning failed as injected");
            }

            var deleted = media.Invocations.Count(x => x.Method.Name == "Delete");
            var recycled = Mocker.GetMock<IRecycleBinProvider>().Invocations.Count(x => x.Method.Name == "DeleteFile");
            var switched = releases.Invocations.Count(x => x.Method.Name == "SetMonitored");
            var attempts = Mocker.GetMock<IUpgradeMediaFiles>().Invocations.Count(x => x.Method.Name == "UpgradeTrackFile");
            TestContext.WriteLine($"CASE fault {fault}: old deleted {deleted}, recycled {recycled}, monitored {switched}, attempts {attempts}, imported {imported}");
            if (fault == "move")
            {
                ExceptionVerification.ExpectedWarns(1);
            }

            deleted.Should().BeLessOrEqualTo(imported);
            recycled.Should().BeLessOrEqualTo(imported);
        }

        [Test]
        public void should_not_import_any_if_there_are_no_approved_decisions()
        {
            Subject.Import(_rejectedDecisions, false).Where(i => i.Result == ImportResultType.Imported).Should().BeEmpty();

            Mocker.GetMock<IMediaFileService>().Verify(v => v.Add(It.IsAny<TrackFile>()), Times.Never());
        }

        [Test]
        public void should_import_each_approved()
        {
            Subject.Import(_approvedDecisions, false).Should().HaveCount(5);
        }

        [Test]
        public void should_only_import_approved()
        {
            var all = new List<ImportDecision<LocalTrack>>();
            all.AddRange(_rejectedDecisions);
            all.AddRange(_approvedDecisions);

            var result = Subject.Import(all, false);

            result.Should().HaveCount(all.Count);
            result.Where(i => i.Result == ImportResultType.Imported).Should().HaveCount(_approvedDecisions.Count);
        }

        [Test]
        public void should_only_import_each_track_once()
        {
            var all = new List<ImportDecision<LocalTrack>>();
            all.AddRange(_approvedDecisions);
            all.Add(new ImportDecision<LocalTrack>(_approvedDecisions.First().Item));

            var result = Subject.Import(all, false);

            result.Where(i => i.Result == ImportResultType.Imported).Should().HaveCount(_approvedDecisions.Count);
        }

        [Test]
        public void should_move_new_downloads()
        {
            Subject.Import(new List<ImportDecision<LocalTrack>> { _approvedDecisions.First() }, true);

            Mocker.GetMock<IUpgradeMediaFiles>()
                  .Verify(v => v.UpgradeTrackFile(It.IsAny<TrackFile>(), _approvedDecisions.First().Item, false),
                          Times.Once());
        }

        [Test]
        public void should_publish_TrackImportedEvent_for_new_downloads()
        {
            Subject.Import(new List<ImportDecision<LocalTrack>> { _approvedDecisions.First() }, true);

            Mocker.GetMock<IEventAggregator>()
                .Verify(v => v.PublishEvent(It.IsAny<TrackImportedEvent>()), Times.Once());
        }

        [Test]
        public void should_not_move_existing_files()
        {
            var track = _approvedDecisions.First();
            track.Item.ExistingFile = true;
            Subject.Import(new List<ImportDecision<LocalTrack>> { track }, false);

            Mocker.GetMock<IUpgradeMediaFiles>()
                  .Verify(v => v.UpgradeTrackFile(It.IsAny<TrackFile>(), _approvedDecisions.First().Item, false),
                          Times.Never());
        }

        [Test]
        public void should_import_larger_files_first()
        {
            var fileDecision = _approvedDecisions.First();
            fileDecision.Item.Size = 1.Gigabytes();

            var sampleDecision = new ImportDecision<LocalTrack>(
                new LocalTrack
                {
                    Artist = fileDecision.Item.Artist,
                    Album = fileDecision.Item.Album,
                    Tracks = new List<Track> { fileDecision.Item.Tracks.First() },
                    Path = @"C:\Test\Music\Alien Ant Farm\Alien Ant Farm - 01 - Pilot.mp3".AsOsAgnostic(),
                    Quality = new QualityModel(Quality.MP3_256),
                    Size = 80.Megabytes()
                });

            var all = new List<ImportDecision<LocalTrack>>();
            all.Add(fileDecision);
            all.Add(sampleDecision);

            var results = Subject.Import(all, false);

            results.Should().HaveCount(all.Count);
            results.Should().ContainSingle(d => d.Result == ImportResultType.Imported);
            results.Should().ContainSingle(d => d.Result == ImportResultType.Imported && d.ImportDecision.Item.Size == fileDecision.Item.Size);
        }

        [Test]
        public void should_copy_when_cannot_move_files_downloads()
        {
            Subject.Import(new List<ImportDecision<LocalTrack>> { _approvedDecisions.First() }, true, new DownloadClientItem { Title = "Alien.Ant.Farm-Truant", CanMoveFiles = false, DownloadClientInfo = _clientInfo });

            Mocker.GetMock<IUpgradeMediaFiles>()
                  .Verify(v => v.UpgradeTrackFile(It.IsAny<TrackFile>(), _approvedDecisions.First().Item, true), Times.Once());
        }

        [Test]
        public void should_use_override_importmode()
        {
            Subject.Import(new List<ImportDecision<LocalTrack>> { _approvedDecisions.First() }, true, new DownloadClientItem { Title = "Alien.Ant.Farm-Truant", CanMoveFiles = false, DownloadClientInfo = _clientInfo }, ImportMode.Move);

            Mocker.GetMock<IUpgradeMediaFiles>()
                  .Verify(v => v.UpgradeTrackFile(It.IsAny<TrackFile>(), _approvedDecisions.First().Item, false), Times.Once());
        }

        [Test]
        public void should_keep_the_row_of_a_library_file()
        {
            var row = Builder<TrackFile>.CreateNew().With(x => x.Id = 77).With(x => x.SceneName = "Scene.Name-GRP").Build();

            Mocker.GetMock<IMediaFileService>()
                .Setup(s => s.GetFileWithPath(It.IsAny<string>()))
                .Returns(row);

            var track = _approvedDecisions.First();
            track.Item.ExistingFile = true;
            Subject.Import(new List<ImportDecision<LocalTrack>> { track }, false);

            Mocker.GetMock<IMediaFileService>()
                .Verify(v => v.CommitImport(track.Item.Release, It.Is<List<TrackFile>>(r => !r.Any()), It.Is<List<TrackFile>>(i => i.Single().Id == 77 && i.Single().SceneName == row.SceneName && i.Single().DateAdded == row.DateAdded), 1), Times.Once());

            Mocker.GetMock<IMediaFileService>()
                .Verify(v => v.Delete(It.IsAny<TrackFile>(), It.IsAny<DeleteMediaFileReason>()), Times.Never());
        }

        [Test]
        public void should_include_scene_name_with_new_downloads()
        {
            var firstDecision = _approvedDecisions.First();
            firstDecision.Item.SceneName = "Artist.Name.Album.Name.TrackNum.Track.Title.MP3256";

            Subject.Import(new List<ImportDecision<LocalTrack>> { _approvedDecisions.First() }, true);

            Mocker.GetMock<IUpgradeMediaFiles>()
                .Verify(v => v.UpgradeTrackFile(It.Is<TrackFile>(e => e.SceneName == firstDecision.Item.SceneName), _approvedDecisions.First().Item, false),
                    Times.Once());
        }

        private (TrackFile Replaced, TrackFile Kept) GivenExistingFilesOnMonitoredRelease()
        {
            var artist = _approvedDecisions.First().Item.Artist;
            var album = _approvedDecisions.First().Item.Album;
            var release = album.AlbumReleases.Value.Single();

            // the new download covers the five tracks of the decisions; a sixth track already has a file
            var coveredTracks = _approvedDecisions.Select(x => x.Item.Tracks.Single()).ToList();
            coveredTracks.First().TrackFileId = 198;

            var keptTrack = Builder<Track>.CreateNew()
                .With(x => x.Id = 99)
                .With(x => x.TrackFileId = 199)
                .Build();

            release.Tracks = coveredTracks.Concat(new[] { keptTrack }).ToList();

            var replaced = Builder<TrackFile>.CreateNew()
                .With(x => x.Id = 198)
                .With(x => x.Path = Path.Combine(artist.Path, "Alien Ant Farm - 01 - Pilot.mp3"))
                .Build();

            var kept = Builder<TrackFile>.CreateNew()
                .With(x => x.Id = 199)
                .With(x => x.Path = Path.Combine(artist.Path, "Alien Ant Farm - 06 - Bonus.mp3"))
                .Build();

            Mocker.GetMock<IMediaFileService>()
                .Setup(s => s.GetFilesByAlbum(album.Id))
                .Returns(new List<TrackFile> { replaced, kept });

            Mocker.GetMock<IDiskProvider>()
                .Setup(s => s.GetParentFolder(It.IsAny<string>()))
                .Returns((string path) => Path.GetDirectoryName(path));

            return (replaced, kept);
        }

        [Test]
        public void should_keep_existing_files_for_tracks_not_covered_when_staying_on_the_same_release()
        {
            var (replaced, kept) = GivenExistingFilesOnMonitoredRelease();

            Subject.Import(_approvedDecisions, true);

            VerifyReplaced(replaced);
        }

        [Test]
        public void should_replace_every_existing_file_when_switching_release()
        {
            var (replaced, kept) = GivenExistingFilesOnMonitoredRelease();

            var otherRelease = Builder<AlbumRelease>.CreateNew()
                .With(x => x.Id = 2)
                .With(x => x.AlbumId = _approvedDecisions.First().Item.Album.Id)
                .With(x => x.Monitored = false)
                .Build();

            _approvedDecisions.ForEach(x => x.Item.Release = otherRelease);

            Subject.Import(_approvedDecisions, true);

            VerifyReplaced(replaced, kept);
        }

        private void GivenAnotherRelease()
        {
            var otherRelease = Builder<AlbumRelease>.CreateNew()
                .With(x => x.Id = 2)
                .With(x => x.AlbumId = _approvedDecisions.First().Item.Album.Id)
                .With(x => x.Monitored = false)
                .Build();

            _approvedDecisions.ForEach(x => x.Item.Release = otherRelease);
        }

        [Test]
        public void should_not_touch_anything_when_rejected_files_leave_too_few_for_a_release_switch()
        {
            GivenExistingFilesOnMonitoredRelease();
            GivenAnotherRelease();

            // the album was accepted, but only one of its files is left
            _approvedDecisions.Skip(1).ToList().ForEach(x => x.Reject(new Rejection("Not an upgrade")));

            Subject.Import(_approvedDecisions, true).Should().NotContain(x => x.Result == ImportResultType.Imported);

            Mocker.GetMock<IMediaFileService>()
                .Verify(v => v.Delete(It.IsAny<TrackFile>(), It.IsAny<DeleteMediaFileReason>()), Times.Never());
            Mocker.GetMock<IRecycleBinProvider>()
                .Verify(v => v.DeleteFile(It.IsAny<string>(), It.IsAny<string>()), Times.Never());
            Mocker.GetMock<IReleaseService>()
                .Verify(v => v.SetMonitored(It.IsAny<AlbumRelease>()), Times.Never());
            ExceptionVerification.ExpectedWarns(1);
        }

        [Test]
        public void should_replace_more_files_than_it_brings_when_the_user_asked_for_it()
        {
            var (replaced, kept) = GivenExistingFilesOnMonitoredRelease();
            GivenAnotherRelease();

            _approvedDecisions.Skip(1).ToList().ForEach(x => x.Reject(new Rejection("Not chosen")));
            _approvedDecisions.First().Item.ReplaceConfirmed = true;

            Subject.Import(_approvedDecisions, true).Should().ContainSingle(x => x.Result == ImportResultType.Imported);

            VerifyReplaced(replaced, kept);
        }

        [Test]
        public void should_put_a_new_album_from_mixed_sources_in_one_folder()
        {
            var folder = new AlbumFolder { Name = "Album" };

            Mocker.GetMock<IAlbumFolderService>()
                  .Setup(s => s.GetNewFolder(It.Is<List<LocalTrack>>(x => x.Count == _approvedDecisions.Count)))
                  .Returns(folder);

            Subject.Import(_approvedDecisions, true);

            _approvedDecisions.Should().OnlyContain(x => x.Item.KeptAlbumFolder == folder);
        }

        [Test]
        public void should_still_import_and_publish_album_event_when_album_extras_fail()
        {
            Mocker.GetMock<IAlbumService>()
                .Setup(s => s.GetAlbum(It.IsAny<int>()))
                .Returns(_approvedDecisions.First().Item.Album);
            Mocker.GetMock<IExtraService>()
                .Setup(s => s.ImportAlbumExtras(It.IsAny<List<ImportDecision<LocalTrack>>>()))
                .Throws(new InvalidOperationException("Common parent dir could not be found, extra files will not be imported"));

            var result = Subject.Import(_approvedDecisions, true);

            result.Where(i => i.Result == ImportResultType.Imported).Should().HaveCount(_approvedDecisions.Count);
            Mocker.GetMock<IEventAggregator>()
                .Verify(v => v.PublishEvent(It.IsAny<AlbumImportedEvent>()), Times.Once());
            ExceptionVerification.ExpectedWarns(1);
        }

        [Test]
        public void should_pass_only_imported_tracks_to_album_extras()
        {
            var failed = _approvedDecisions.First().Item;

            Mocker.GetMock<IAlbumService>()
                .Setup(s => s.GetAlbum(It.IsAny<int>()))
                .Returns(failed.Album);
            Mocker.GetMock<IUpgradeMediaFiles>()
                .Setup(s => s.UpgradeTrackFile(It.IsAny<TrackFile>(), failed, It.IsAny<bool>()))
                .Throws(new PathTooLongException("File name too long"));

            Subject.Import(_approvedDecisions, true);

            Mocker.GetMock<IExtraService>()
                .Verify(v => v.ImportAlbumExtras(It.Is<List<ImportDecision<LocalTrack>>>(d => d.Count == _approvedDecisions.Count - 1 && d.All(x => x.Item != failed))),
                        Times.Once());
            ExceptionVerification.ExpectedWarns(1);
        }

        [Test]
        public void should_keep_new_tracks_with_the_files_the_album_keeps()
        {
            var keptFolder = new AlbumFolder { Name = "Alien Ant Farm - ANThology (2001) [CD][FLAC 16bit]", Flat = true };
            Mocker.GetMock<IAlbumFolderService>()
                  .Setup(s => s.GetKeptFolder(It.IsAny<Artist>(), It.IsAny<int>(), It.IsAny<ICollection<int>>()))
                  .Returns(keptFolder);

            var decisions = _approvedDecisions.Take(2).ToList();
            var importing = decisions.SelectMany(d => d.Item.Tracks).Select(t => t.Id).ToList();

            Subject.Import(decisions, false);

            decisions.Should().OnlyContain(d => d.Item.KeptAlbumFolder == keptFolder);
            Mocker.GetMock<IAlbumFolderService>()
                  .Verify(v => v.GetKeptFolder(decisions.First().Item.Artist,
                                               decisions.First().Item.Album.Id,
                                               It.Is<ICollection<int>>(ids => ids.Count == importing.Count && importing.All(ids.Contains))),
                          Times.Once());
        }

        [Test]
        public void should_not_look_for_a_kept_folder_for_files_already_in_the_library()
        {
            _approvedDecisions.ForEach(d => d.Item.ExistingFile = true);

            Subject.Import(_approvedDecisions, false);

            Mocker.GetMock<IAlbumFolderService>()
                  .Verify(v => v.GetKeptFolder(It.IsAny<Artist>(), It.IsAny<int>(), It.IsAny<ICollection<int>>()), Times.Never());
        }
    }
}
