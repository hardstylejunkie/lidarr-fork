using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Extras;
using NzbDrone.Core.Extras.Others;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.MediaFiles.TrackImport;
using NzbDrone.Core.Music;
using NzbDrone.Core.Organizer;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Test.Common;

namespace NzbDrone.Core.Test.Extras
{
    public class ExtraServiceFixture : CoreTest<ExtraService>
    {
        private string _albumDir;
        private Artist _artist;
        private Album _album;

        [SetUp]
        public void CommonSetup()
        {
            var artistDir = @"C:\Test\Music\Foo Fooers".AsOsAgnostic();
            _artist = new Artist()
            {
                QualityProfile = new QualityProfile { Items = Qualities.QualityFixture.GetDefaultQualities() },
                Path = artistDir,
            };
            _album = new Album()
            {
                Id = 15,
                Artist = _artist,
                Title = "Twenty Thirties",
            };
            var release = new AlbumRelease()
            {
                AlbumId = _album.Id,
                Monitored = true,
            };
            _album.AlbumReleases = new List<AlbumRelease> { release };
            _albumDir = Path.Combine(_artist.Path, $"{_album.Title} (1995) [FLAC]");

            Mocker.GetMock<IDiskProvider>()
                .Setup(x => x.GetParentFolder(It.IsAny<string>()))
                .Returns<string>(arg => Path.GetDirectoryName(arg.AsOsAgnostic()));

            Mocker.GetMock<IConfigService>()
                .Setup(x => x.ImportExtraFiles).Returns(true);
            Mocker.GetMock<IConfigService>()
                .Setup(x => x.ExtraFileExtensions).Returns(".cue,.nfo,.log,.jpg");

            // Rename on by default
            var cfg = NamingConfig.Default;
            cfg.RenameTracks = true;
            Mocker.GetMock<INamingConfigService>().Setup(x => x.GetConfig()).Returns(cfg);
        }

        public class AlbumImportTests : ExtraServiceFixture
        {
            private List<ImportDecision<LocalTrack>> _importDecisions;
            private List<string> _importDirExtraFiles;

            [SetUp]
            public void Setup()
            {
                var track = NewTrack(_album, _albumDir, "01 - hello world.flac");
                _importDecisions = new ()
                {
                    new ImportDecision<LocalTrack>(track)
                };
                _importDirExtraFiles = new List<string>
                {
                    Path.Combine(_albumDir, "album.cue"),
                    Path.Combine(_albumDir, "albumfoo_barz.jpg"),
                    Path.Combine(_albumDir, "release.nfo"),
                    Path.Combine(_albumDir, "eac.log"),
                };

                Mocker.GetMock<IMediaFileService>().Setup(x => x.GetFilesByArtist(_album.ArtistId))
                    .Returns(track.Tracks.Select(t => t.TrackFile.Value).ToList());
                Mocker.GetMock<ITrackService>().Setup(x => x.GetTracksByArtist(_album.ArtistId))
                    .Returns(new List<Track> { track.Tracks.Single() });
            }

            [Test]
            public void should_import_extras_during_manual_import_with_naming_config_having_rename_on()
            {
                SetupFilesUnderCommonDir(_albumDir, _importDecisions.Select(d => d.Item.Path).Concat(_importDirExtraFiles));

                // act
                Subject.ImportAlbumExtras(_importDecisions);

                // assert
                Mocker.GetMock<IOtherExtraFileService>()
                    .Verify(x => x.Upsert(It.Is<List<OtherExtraFile>>(arg => arg.Count == _importDirExtraFiles.Count)));
            }

            [TestCase(false)]
            [TestCase(true)]
            public void should_not_import_extras_when_no_separate_album_dir_set(bool testStandardTrackFormat)
            {
                SetupFilesUnderCommonDir(_albumDir, _importDecisions.Select(d => d.Item.Path).Concat(_importDirExtraFiles));

                var cfg = NamingConfig.Default;
                cfg.RenameTracks = true;

                // modify either standard or multidisc format to test both branches:
                if (testStandardTrackFormat)
                {
                    cfg.StandardTrackFormat = "{Artist Name} - {Album Title} - {track:00} - {Track Title}";
                }
                else
                {
                    cfg.MultiDiscTrackFormat = "{Medium Format} {medium:00}/{Artist Name} - {Album Title} - {track:00} - {Track Title}";
                }

                SetupNamingConfig(cfg);

                Subject.ImportAlbumExtras(_importDecisions);

                Mocker.GetMock<IOtherExtraFileService>().VerifyNoOtherCalls();
            }

            [Test]
            public void should_import_extra_from_multi_cd_root_dir()
            {
                var cd1Subdir = Path.Combine(_albumDir, "CD1");
                var cd2Subdir = Path.Combine(_albumDir, "CD2");

                var cd1Track = NewTrack(_album, cd1Subdir, "101 - Foo Track.flac");
                var cd2Track = NewTrack(_album, cd2Subdir, "201 - bonustrackbar.flac");

                var extraFileInAlbumRoot = Path.Combine(_albumDir, "album.cue");

                SetupFilesUnderCommonDir(_albumDir, cd1Track.Path, cd2Track.Path, extraFileInAlbumRoot);

                // act
                var decisions = new List<ImportDecision<LocalTrack>>
                {
                    new ImportDecision<LocalTrack>(cd1Track),
                    new ImportDecision<LocalTrack>(cd2Track),
                };

                Subject.ImportAlbumExtras(decisions);

                // assert
                Mocker.GetMock<IOtherExtraFileService>()
                    .Verify(x => x.Upsert(It.Is<List<OtherExtraFile>>(arg => arg.Count == 1)));
                Mocker.GetMock<IOtherExtraFileService>()
                    .Verify(x => x.Upsert(
                        It.Is<List<OtherExtraFile>>(
                            arg => arg.Single().Extension == ".cue"
                                && arg.Single().RelativePath.AsOsAgnostic() == _artist.Path.GetRelativePath(extraFileInAlbumRoot).AsOsAgnostic())));
            }

            [TestCase("")]
            [TestCase("extras_subdir")]
            public void should_move_album_extra_to_correct_subdir_on_artist_renamed_event(string extraFilesDir)
            {
                var newDir = $"{_albumDir} [Release FOO]".AsOsAgnostic();
                var renamed = new List<RenamedTrackFile>();
                foreach (var import in _importDecisions)
                {
                    renamed.Add(new RenamedTrackFile()
                    {
                        PreviousPath = import.Item.Path,
                        TrackFile = new TrackFile()
                        {
                            Id = 11,
                            Album = _album,
                            AlbumId = _album.Id,
                            Path = import.Item.Path.Replace(_albumDir, newDir),
                            Tracks = new List<Track>()
                            {
                                new Track() { Album = _album, Artist = _artist, TrackFileId = 11 },
                            }
                        },
                    });
                }

                var relativePathBeforeMove = Path.Combine(new DirectoryInfo(_albumDir).Name, extraFilesDir, "album.cue");
                var albumExtra = new OtherExtraFile
                {
                    Id = 251,
                    AlbumId = _album.Id,
                    ArtistId = _album.ArtistId,
                    RelativePath = relativePathBeforeMove,
                    Extension = ".cue",
                    Added = DateTime.UtcNow,
                    TrackFileId = null,
                };

                Mocker.GetMock<IOtherExtraFileService>().Setup(x => x.GetFilesByArtist(_album.ArtistId))
                    .Returns(new List<OtherExtraFile>() { albumExtra });

                // act
                Subject.Handle(new ArtistRenamedEvent(_artist, renamed));

                var expectedExtraDir = Path.Combine(newDir, extraFilesDir);

                // assert
                Mocker.GetMock<IDiskProvider>()
                    .Verify(x => x.MoveFile(
                        It.Is<string>(arg => arg.Contains(relativePathBeforeMove)),
                        It.Is<string>(arg => arg.Contains(expectedExtraDir)),
                        It.IsAny<bool>()), Times.Once);
                Mocker.GetMock<IOtherExtraFileService>()
                    .Verify(x => x.Upsert(It.Is<List<OtherExtraFile>>(arg => arg.Count == 1)));
            }

            [Test]
            public void should_move_album_extras_for_multicd_release_on_artist_renamed_event()
            {
                var newAlbumDir = $"{_albumDir} 2CDs".AsOsAgnostic();

                var oldCd1Subdir = Path.Combine(_albumDir, "Disk 1");
                var oldCd2Subdir = Path.Combine(_albumDir, "Disk 2");
                var cd1Subdir = Path.Combine(newAlbumDir, "CD1");
                var cd2Subdir = Path.Combine(newAlbumDir, "CD2");
                var cd1Track = NewTrack(_album, cd1Subdir, "101 - Foo Track.flac");
                var cd2Track = NewTrack(_album, cd2Subdir, "201 - bonustrackbar.flac");

                var renamed = new List<RenamedTrackFile>()
                {
                    new RenamedTrackFile
                    {
                        PreviousPath = Path.Combine(oldCd1Subdir, "101 - Foo Track.flac"),
                        TrackFile = cd1Track.Tracks.Single().TrackFile.Value,
                    },
                    new RenamedTrackFile
                    {
                        PreviousPath = Path.Combine(oldCd2Subdir, "201 - bonustrackbar.flac"),
                        TrackFile = cd2Track.Tracks.Single().TrackFile.Value,
                    },
                };

                var albumDirExtraOldRelativePath = Path.Combine(new DirectoryInfo(_albumDir).Name, "album.cue");
                var albumExtraAtRoot = new OtherExtraFile
                {
                    Id = 251,
                    AlbumId = _album.Id,
                    ArtistId = _album.ArtistId,
                    RelativePath = albumDirExtraOldRelativePath,
                    Extension = ".cue",
                    Added = DateTime.UtcNow,
                    TrackFileId = null,
                };

                var cd1ExtraOldRelativePath = Path.Combine(_artist.Path.GetRelativePath(oldCd1Subdir), "cd1.log");
                var cd1ExtraFile = new OtherExtraFile()
                {
                    Id = 252,
                    AlbumId = _album.Id,
                    ArtistId = _album.ArtistId,
                    RelativePath = cd1ExtraOldRelativePath,
                    Extension = ".log",
                    Added = DateTime.UtcNow,
                    TrackFileId = null,
                };

                Mocker.GetMock<IOtherExtraFileService>().Setup(x => x.GetFilesByArtist(_album.ArtistId))
                    .Returns(new List<OtherExtraFile>() { albumExtraAtRoot, cd1ExtraFile });

                // act
                Subject.Handle(new ArtistRenamedEvent(_artist, renamed));

                // verify
                Mocker.GetMock<IOtherExtraFileService>()
                    .Verify(x => x.Upsert(It.Is<List<OtherExtraFile>>(arg => arg.Count == 2)));

                // assert
                Mocker.GetMock<IDiskProvider>()
                    .Verify(x => x.MoveFile(
                        It.Is<string>(arg => arg.EndsWithIgnoreCase(albumDirExtraOldRelativePath)),
                        It.Is<string>(arg => arg.StartsWith(newAlbumDir)),
                        It.IsAny<bool>()), Times.Once);

                Mocker.GetMock<IDiskProvider>()
                    .Verify(x => x.MoveFile(
                        It.Is<string>(arg => arg.EndsWithIgnoreCase(cd1ExtraOldRelativePath)),
                        It.Is<string>(arg => arg.StartsWith(cd1Subdir)),
                        It.IsAny<bool>()), Times.Once);
            }
        }

        public class AlbumDownloadTests : ExtraServiceFixture
        {
            private string _downloadDir;
            private List<ImportDecision<LocalTrack>> _approvedDownloadDecisions;
            private List<string> _downloadDirExtraFiles;

            [SetUp]
            public void Setup()
            {
                _downloadDir = @"C:\temp\downloads\Artist - TT (1995) FLAC".AsOsAgnostic();
                var downloadedTrack = NewTrack(_album, _albumDir, "01 - First seconds.flac", _downloadDir);
                _approvedDownloadDecisions = new List<ImportDecision<LocalTrack>>()
                {
                    new ImportDecision<LocalTrack>(downloadedTrack),
                };
                _downloadDirExtraFiles = new List<string>
                {
                    Path.Combine(_downloadDir, "album.cue"),
                    Path.Combine(_downloadDir, "cover.nfo"),
                    Path.Combine(_downloadDir, "eac.log"),
                };
            }

            [Test]
            public void should_not_collect_extras_of_other_downloads_for_a_loose_track()
            {
                var category = @"C:\downloads".AsOsAgnostic();
                var other = Path.Combine(category, "Other-WEB-FLAC-GRP");
                var track = NewTrack(_album, _albumDir, "single.flac", category);
                var unrelated = Path.Combine(other, "cover.jpg");
                SetupFilesUnderCommonDir(category, track.Path, Path.Combine(other, "a.flac"), unrelated);
                Mocker.GetMock<IDiskProvider>().Setup(x => x.GetDirectories(category)).Returns(new[] { other });
                Subject.ImportAlbumExtras(new List<ImportDecision<LocalTrack>> { new ImportDecision<LocalTrack>(track) });
                Mocker.GetMock<IDiskTransferService>().Verify(x => x.TransferFile(unrelated, It.IsAny<string>(), It.IsAny<TransferMode>(), It.IsAny<bool>()), Times.Never);
            }

            [TestCase("downloads")]
            [TestCase("complete")]
            [TestCase("music")]
            [TestCase("lidarr")]
            [TestCase("!slskd_dl")]
            public void should_not_collect_what_is_left_between_separate_downloads(string categoryName)
            {
                var category = Path.Combine(@"C:\data".AsOsAgnostic(), categoryName);
                var a = NewTrack(_album, _albumDir, "a.flac", Path.Combine(category, "Artist-TT-WEB-FLAC-1995-GRPA"));
                var b = NewTrack(_album, _albumDir, "b.flac", Path.Combine(category, "Artist-TT-WEB-FLAC-1995-GRPB"));
                var own = Path.Combine(category, "Artist-TT-WEB-FLAC-1995-GRPA", "cover.jpg");
                SetupFilesUnderCommonDir(category, a.Path, b.Path, own, Path.Combine(category, "Other-WEB-FLAC-2001-GRP", "cover.jpg"), Path.Combine(category, "folder.jpg"));

                Subject.ImportAlbumExtras(new List<ImportDecision<LocalTrack>> { new ImportDecision<LocalTrack>(a), new ImportDecision<LocalTrack>(b) });

                Mocker.GetMock<IDiskTransferService>().Verify(x => x.TransferFile(own, Path.Combine(_albumDir, "cover.jpg"), It.IsAny<TransferMode>(), It.IsAny<bool>()), Times.Once);
                Mocker.GetMock<IDiskTransferService>().VerifyNoOtherCalls();
            }

            [TestCase("Scans")]
            [TestCase("Artwork_600dpi")]
            [TestCase("CD2")]
            public void should_import_the_usual_folders_of_a_release_without_a_name(string folder)
            {
                var obfuscated = @"C:\data\a8f7d6e5c4b3".AsOsAgnostic();
                var track = NewTrack(_album, _albumDir, "a.flac", obfuscated);
                var scan = Path.Combine(obfuscated, folder, "front.jpg");
                SetupFilesUnderCommonDir(obfuscated, track.Path, scan);

                Subject.ImportAlbumExtras(new List<ImportDecision<LocalTrack>> { new ImportDecision<LocalTrack>(track) });

                Mocker.GetMock<IDiskTransferService>().Verify(x => x.TransferFile(scan, Path.Combine(_albumDir, folder, "front.jpg"), It.IsAny<TransferMode>(), It.IsAny<bool>()), Times.Once);
            }

            [Test]
            public void should_not_import_extras_for_tracks_without_an_album_folder()
            {
                var track = NewTrack(_album, _artist.Path, "a.flac", _downloadDir);
                SetupFilesUnderCommonDir(_downloadDir, track.Path, Path.Combine(_downloadDir, "cover.jpg"));

                Subject.ImportAlbumExtras(new List<ImportDecision<LocalTrack>> { new ImportDecision<LocalTrack>(track) });

                Mocker.GetMock<IDiskTransferService>().VerifyNoOtherCalls();
            }

            [Test]
            public void should_import_extras_of_a_release_that_left_files_behind()
            {
                var track = NewTrack(_album, _albumDir, "01 - First seconds.flac", _downloadDir);
                var cover = Path.Combine(_downloadDir, "cover.jpg");
                SetupFilesUnderCommonDir(_downloadDir, track.Path, Path.Combine(_downloadDir, "02 - no upgrade.flac"), Path.Combine(_downloadDir, "03 - no upgrade.flac"), cover);

                Subject.ImportAlbumExtras(new List<ImportDecision<LocalTrack>> { new ImportDecision<LocalTrack>(track) });

                Mocker.GetMock<IDiskTransferService>().Verify(x => x.TransferFile(cover, Path.Combine(_albumDir, "cover.jpg"), It.IsAny<TransferMode>(), It.IsAny<bool>()), Times.Once);
            }

            [Test]
            public void should_not_collect_extras_lying_between_loose_downloads()
            {
                var category = @"C:\downloads".AsOsAgnostic();
                var track = NewTrack(_album, _albumDir, "single.flac", category);
                SetupFilesUnderCommonDir(category, track.Path, Path.Combine(category, "another.flac"), Path.Combine(category, "another.jpg"));

                Subject.ImportAlbumExtras(new List<ImportDecision<LocalTrack>> { new ImportDecision<LocalTrack>(track) });

                Mocker.GetMock<IDiskTransferService>().VerifyNoOtherCalls();
            }

            [Test]
            public void should_keep_album_art_in_the_album_folder_when_a_disc_folder_is_below_it()
            {
                var a = NewTrack(_album, _albumDir, "a.flac", _downloadDir);
                var b = NewTrack(_album, Path.Combine(_albumDir, "CD2"), "b.flac", _downloadDir);
                var cover = Path.Combine(_downloadDir, "cover.jpg");
                SetupFilesUnderCommonDir(_downloadDir, a.Path, b.Path, cover);
                Subject.ImportAlbumExtras(new List<ImportDecision<LocalTrack>> { new ImportDecision<LocalTrack>(a), new ImportDecision<LocalTrack>(b) });
                Mocker.GetMock<IDiskTransferService>().Verify(x => x.TransferFile(cover, Path.Combine(_albumDir, "cover.jpg"), It.IsAny<TransferMode>(), It.IsAny<bool>()), Times.Once);
            }

            [Test]
            public void should_keep_the_logs_of_both_discs_in_a_flat_album_folder()
            {
                var cd1 = Path.Combine(_downloadDir, "CD1");
                var cd2 = Path.Combine(_downloadDir, "CD2");
                var a = NewTrack(_album, _albumDir, "a.flac", cd1);
                var b = NewTrack(_album, _albumDir, "b.flac", cd2);
                SetupFilesUnderCommonDir(_downloadDir, a.Path, b.Path, Path.Combine(cd1, "eac.log"), Path.Combine(cd2, "eac.log"));
                Mocker.GetMock<IDiskProvider>().Setup(x => x.GetDirectories(_downloadDir)).Returns(new[] { cd1, cd2 });
                Subject.ImportAlbumExtras(new List<ImportDecision<LocalTrack>> { new ImportDecision<LocalTrack>(a), new ImportDecision<LocalTrack>(b) });
                Mocker.GetMock<IDiskTransferService>().Verify(x => x.TransferFile(It.IsAny<string>(), Path.Combine(_albumDir, "eac.log"), It.IsAny<TransferMode>(), true), Times.AtMostOnce);
            }

            [TestCase(false)]
            [TestCase(true)]
            public void should_not_come_back_to_a_skipped_folder(bool secondSource)
            {
                var category = @"C:\downloads".AsOsAgnostic();
                var first = Path.Combine(category, "First");
                var second = Path.Combine(category, "Second");
                var other = Path.Combine(first, "Other");
                var a = NewTrack(_album, _albumDir, "01.flac", first);
                var b = NewTrack(_album, _albumDir, "02.flac", second);
                var unrelated = Path.Combine(other, "cover.jpg");
                SetupFilesUnderCommonDir(category, a.Path, b.Path, Path.Combine(other, "unrelated.flac"), unrelated);
                Mocker.GetMock<IDiskProvider>().Setup(x => x.GetDirectories(category)).Returns(new[] { first, second });
                Mocker.GetMock<IDiskProvider>().Setup(x => x.GetDirectories(first)).Returns(new[] { other });
                var selected = new List<ImportDecision<LocalTrack>> { new ImportDecision<LocalTrack>(a) };
                if (secondSource)
                {
                    selected.Add(new ImportDecision<LocalTrack>(b));
                }

                Subject.ImportAlbumExtras(selected);
                Mocker.GetMock<IDiskTransferService>().Verify(x => x.TransferFile(unrelated, It.IsAny<string>(), It.IsAny<TransferMode>(), It.IsAny<bool>()), Times.Never);
            }

            [Test]
            public void should_not_collect_artwork_another_download_left_behind()
            {
                var category = @"C:\downloads".AsOsAgnostic();
                var other = Path.Combine(category, "Other-WEB-FLAC-GRP");
                var track = NewTrack(_album, _albumDir, "single.flac", category);
                var unrelated = Path.Combine(other, "cover.jpg");
                SetupFilesUnderCommonDir(category, track.Path, unrelated);
                Mocker.GetMock<IDiskProvider>().Setup(x => x.GetDirectories(category)).Returns(new[] { other });
                Subject.ImportAlbumExtras(new List<ImportDecision<LocalTrack>> { new ImportDecision<LocalTrack>(track) });
                Mocker.GetMock<IDiskTransferService>().Verify(x => x.TransferFile(unrelated, It.IsAny<string>(), It.IsAny<TransferMode>(), It.IsAny<bool>()), Times.Never);
            }

            [Test]
            public void should_import_extras_from_download_location()
            {
                SetupFilesUnderCommonDir(_downloadDir, _approvedDownloadDecisions.Select(d => d.Item.Path).Concat(_downloadDirExtraFiles));

                Subject.ImportAlbumExtras(_approvedDownloadDecisions);

                Mocker.GetMock<IOtherExtraFileService>()
                    .Verify(x => x.Upsert(It.Is<List<OtherExtraFile>>(arg => arg.Count == _downloadDirExtraFiles.Count)));
                foreach (var sourcePath in _downloadDirExtraFiles)
                {
                    Mocker.GetMock<IDiskTransferService>()
                        .Verify(x => x.TransferFile(
                            It.Is<string>(arg => arg.AsOsAgnostic() == sourcePath.AsOsAgnostic()),
                            It.Is<string>(arg => arg.AsOsAgnostic().StartsWith(_albumDir.AsOsAgnostic())),
                            It.IsAny<TransferMode>(),
                            It.IsAny<bool>()));
                }
            }

            [Test]
            public void should_not_import_track_specific_extras()
            {
                var trackName = Path.GetFileNameWithoutExtension(_approvedDownloadDecisions.First().Item.Path);
                var trackExtra = Path.Combine(_downloadDir, $"{trackName}.cue");

                SetupFilesUnderCommonDir(_downloadDir,
                    _approvedDownloadDecisions.Select(d => d.Item.Path).Concat(_downloadDirExtraFiles)
                        .Append(trackExtra));

                Subject.ImportAlbumExtras(_approvedDownloadDecisions);

                Mocker.GetMock<IOtherExtraFileService>()
                    .Verify(x => x.Upsert(It.Is<List<OtherExtraFile>>(arg => arg.Count == _downloadDirExtraFiles.Count)));

                Mocker.GetMock<IDiskTransferService>()
                    .Verify(x => x.TransferFile(
                        It.Is<string>(arg => arg.AsOsAgnostic() == trackExtra.AsOsAgnostic()),
                        It.IsAny<string>(),
                        It.IsAny<TransferMode>(),
                        It.IsAny<bool>()),
                    Times.Never);
            }

            [Test]
            public void should_not_scan_category_dir_when_tracks_come_from_separate_downloads()
            {
                var categoryDir = @"C:\temp\downloads".AsOsAgnostic();
                var downloadA = Path.Combine(categoryDir, "Artist-TT-WEB-FLAC-1995-GRPA");
                var downloadB = Path.Combine(categoryDir, "Artist-TT-WEB-FLAC-1995-GRPB");
                var otherDownload = Path.Combine(categoryDir, "Someone_Else-Other_Album-WEB-FLAC-2001-GRPC");

                var trackA = NewTrack(_album, _albumDir, "01 - First seconds.flac", downloadA);
                var trackB = NewTrack(_album, _albumDir, "02 - Second seconds.flac", downloadB);
                var extraA = Path.Combine(downloadA, "cover.jpg");
                var extraB = Path.Combine(downloadB, "album.cue");
                var otherExtra = Path.Combine(otherDownload, "other.nfo");

                SetupFilesUnderCommonDir(categoryDir, trackA.Path, trackB.Path, extraA, extraB, Path.Combine(otherDownload, "01 - other.flac"), otherExtra);
                Mocker.GetMock<IDiskProvider>()
                    .Setup(x => x.GetDirectories(It.Is<string>(arg => arg.AsOsAgnostic() == categoryDir)))
                    .Returns(new[] { downloadA, downloadB, otherDownload });

                Subject.ImportAlbumExtras(new List<ImportDecision<LocalTrack>>
                {
                    new ImportDecision<LocalTrack>(trackA),
                    new ImportDecision<LocalTrack>(trackB),
                });

                Mocker.GetMock<IDiskTransferService>()
                    .Verify(x => x.TransferFile(
                        It.Is<string>(arg => arg.AsOsAgnostic() == otherExtra),
                        It.IsAny<string>(),
                        It.IsAny<TransferMode>(),
                        It.IsAny<bool>()),
                    Times.Never);

                foreach (var sourcePath in new[] { extraA, extraB })
                {
                    Mocker.GetMock<IDiskTransferService>()
                        .Verify(x => x.TransferFile(
                            It.Is<string>(arg => arg.AsOsAgnostic() == sourcePath),
                            It.Is<string>(arg => arg.AsOsAgnostic().StartsWith(_albumDir.AsOsAgnostic())),
                            It.IsAny<TransferMode>(),
                            It.IsAny<bool>()));
                }
            }

            [Test]
            public void should_scan_album_dir_of_multi_disc_download_with_extras_only_subdir()
            {
                var cd1 = Path.Combine(_downloadDir, "CD1");
                var cd2 = Path.Combine(_downloadDir, "CD2");
                var scans = Path.Combine(_downloadDir, "Scans");

                var cd1Track = NewTrack(_album, Path.Combine(_albumDir, "CD 01"), "101 - Foo Track.flac", cd1);
                var cd2Track = NewTrack(_album, Path.Combine(_albumDir, "CD 02"), "201 - Bar Track.flac", cd2);
                var rootExtra = Path.Combine(_downloadDir, "album.cue");
                var scan = Path.Combine(scans, "front.jpg");

                SetupFilesUnderCommonDir(_downloadDir, cd1Track.Path, cd2Track.Path, rootExtra, scan);
                Mocker.GetMock<IDiskProvider>()
                    .Setup(x => x.GetDirectories(It.Is<string>(arg => arg.AsOsAgnostic() == _downloadDir)))
                    .Returns(new[] { cd1, cd2, scans });

                Subject.ImportAlbumExtras(new List<ImportDecision<LocalTrack>>
                {
                    new ImportDecision<LocalTrack>(cd1Track),
                    new ImportDecision<LocalTrack>(cd2Track),
                });

                foreach (var sourcePath in new[] { rootExtra, scan })
                {
                    Mocker.GetMock<IDiskTransferService>()
                        .Verify(x => x.TransferFile(
                            It.Is<string>(arg => arg.AsOsAgnostic() == sourcePath),
                            It.IsAny<string>(),
                            It.IsAny<TransferMode>(),
                            It.IsAny<bool>()));
                }
            }

            [Test]
            public void should_skip_decisions_whose_tracks_have_no_file()
            {
                var failedTrack = NewTrack(_album, _albumDir, "02 - Too long a title.flac", _downloadDir);
                failedTrack.Tracks.Single().TrackFile = new LazyLoaded<TrackFile>(null);
                _approvedDownloadDecisions.Add(new ImportDecision<LocalTrack>(failedTrack));

                SetupFilesUnderCommonDir(_downloadDir, _approvedDownloadDecisions.Select(d => d.Item.Path).Concat(_downloadDirExtraFiles));

                Subject.ImportAlbumExtras(_approvedDownloadDecisions);

                Mocker.GetMock<IOtherExtraFileService>()
                    .Verify(x => x.Upsert(It.Is<List<OtherExtraFile>>(arg => arg.Count == _downloadDirExtraFiles.Count)));
            }

            [Test]
            public void should_do_nothing_when_no_track_got_a_file()
            {
                var failedTrack = _approvedDownloadDecisions.Single().Item;
                failedTrack.Tracks.Single().TrackFile = new LazyLoaded<TrackFile>(null);

                SetupFilesUnderCommonDir(_downloadDir, _approvedDownloadDecisions.Select(d => d.Item.Path).Concat(_downloadDirExtraFiles));

                Subject.ImportAlbumExtras(_approvedDownloadDecisions);

                Mocker.GetMock<IOtherExtraFileService>().VerifyNoOtherCalls();
                Mocker.GetMock<IDiskTransferService>().VerifyNoOtherCalls();
            }

            [Test]
            public void should_import_with_extensions_from_settings()
            {
                SetupFilesUnderCommonDir(_downloadDir, _downloadDirExtraFiles);

                Mocker.GetMock<IConfigService>()
                    .Setup(x => x.ExtraFileExtensions)
                    .Returns(".cue, .txt");

                Subject.ImportAlbumExtras(_approvedDownloadDecisions);

                Mocker.GetMock<IOtherExtraFileService>()
                    .Verify(x => x.Upsert(It.Is<List<OtherExtraFile>>(
                        arg => arg.Count == 1
                        && arg.Single().Extension == ".cue")));
            }

            [Test]
            public void should_not_import_extras_with_naming_cfg_having_rename_off()
            {
                SetupFilesUnderCommonDir(_downloadDir,
                    _approvedDownloadDecisions.Select(d => d.Item.Path)
                        .Concat(_downloadDirExtraFiles));

                var cfg = NamingConfig.Default;
                cfg.RenameTracks = false; // explicitly set for readability
                SetupNamingConfig(cfg);

                Subject.ImportAlbumExtras(_approvedDownloadDecisions);

                Mocker.GetMock<IOtherExtraFileService>().VerifyNoOtherCalls();
            }

            [TestCase("{Album Title} ({Release Year})")]
            [TestCase("{ALBUM TITLE} ({Release Year})")]
            [TestCase("{Album Title}")]
            [TestCase("{Album.Title}")]
            [TestCase("{Album_Title}")]
            public void should_import_extras_rename_pattern_contains_album_title(string albumDirPattern)
            {
                SetupFilesUnderCommonDir(_downloadDir,
                    _approvedDownloadDecisions.Select(d => d.Item.Path)
                        .Concat(_downloadDirExtraFiles));

                var cfg = NamingConfig.Default;
                cfg.RenameTracks = true;

                cfg.StandardTrackFormat = cfg.StandardTrackFormat
                    .Replace("{Album Title} ({Release Year})", albumDirPattern);
                cfg.MultiDiscTrackFormat = cfg.MultiDiscTrackFormat
                    .Replace("{Album Title} ({Release Year})", albumDirPattern);

                SetupNamingConfig(cfg);

                // act
                Subject.ImportAlbumExtras(_approvedDownloadDecisions);

                // assert
                Mocker.GetMock<IOtherExtraFileService>()
                    .Verify(x => x.Upsert(It.Is<List<OtherExtraFile>>(arg => arg.Count == _downloadDirExtraFiles.Count)));
            }

            [Test]
            public void should_import_extra_from_multi_cd_subdirs()
            {
                var cd1Source = Path.Combine(_downloadDir, "CD1");
                var cd2Source = Path.Combine(_downloadDir, "CD2");
                var cd1Destination = Path.Combine(_albumDir, "Disk 1");
                var cd2Destination = Path.Combine(_albumDir, "Disk 2");

                var cd1Track = NewTrack(_album, cd1Destination, "101 - Foo Track.flac", cd1Source);
                var cd2Track = NewTrack(_album, cd2Destination, "201 - bonustrackbar.flac", cd2Source);
                var decisions = new List<ImportDecision<LocalTrack>>
                {
                    new ImportDecision<LocalTrack>(cd1Track),
                    new ImportDecision<LocalTrack>(cd2Track),
                };
                var cd1Extra = Path.Combine(cd1Source, "cd1_foo.cue");
                var cd2Extra = Path.Combine(cd2Source, "cd2_bar.cue");

                SetupFilesUnderCommonDir(_downloadDir, cd1Track.Path, cd1Extra, cd2Track.Path, cd2Extra);

                Subject.ImportAlbumExtras(decisions);

                Mocker.GetMock<IOtherExtraFileService>()
                    .Verify(x => x.Upsert(It.Is<List<OtherExtraFile>>(arg => arg.Count == 2)));
            }

            [Test]
            public void should_import_from_separate_extras_dir_having_no_tracks()
            {
                var cd1Track = NewTrack(_album, _albumDir, "101 - Foo Track.flac", _downloadDir);
                var cd2Track = NewTrack(_album, _albumDir, "201 - Bonustrackbar.flac", _downloadDir);
                var extraFileInRoot = Path.Combine(_downloadDir, "cuesheet.cue");
                var extraFileInSubdir = Path.Combine(_downloadDir, "artwork", "cover.jpg");

                SetupFilesUnderCommonDir(_downloadDir, cd1Track.Path, cd2Track.Path, extraFileInRoot, extraFileInSubdir);
                var decisions = new List<ImportDecision<LocalTrack>>
                {
                    new ImportDecision<LocalTrack>(cd1Track),
                    new ImportDecision<LocalTrack>(cd2Track),
                };
                Subject.ImportAlbumExtras(decisions);

                // assert
                Mocker.GetMock<IOtherExtraFileService>()
                    .Verify(x => x.Upsert(It.Is<List<OtherExtraFile>>(arg => arg.Count == 2)));
            }

            [TestCase(new string[] { "" }, null)]
            [TestCase(new string[] { "files" }, null)]
            [TestCase(new string[] { "first", "second_dir" }, null)]
            [TestCase(new string[] { "Disk 1" }, new string[] { "CD1" })]
            [TestCase(new string[] { "Disk 2", "cd2_extras" }, new string[] { "CD2", "cd2_extras" })]
            public void should_copy_multicd_extra_file_to_correct_subdirectory(string[] sourcePathDirs, string[] destinationPathDirs = null)
            {
                var relativeSourcePath = Path.Combine(sourcePathDirs);
                var relativeDestinationPath = destinationPathDirs != null ? Path.Combine(destinationPathDirs) : relativeSourcePath;

                var cd1Source = Path.Combine(_downloadDir, "Disk 1");
                var cd2Source = Path.Combine(_downloadDir, "Disk 2");
                var cd1Destination = Path.Combine(_albumDir, "CD1");
                var cd2Destination = Path.Combine(_albumDir, "CD2");

                var cd1Track = NewTrack(_album, cd1Destination, "101 - Foo Track.flac", cd1Source);
                var cd2Track = NewTrack(_album, cd2Destination, "201 - bonustrackbar.flac", cd2Source);
                var extraFileName = "foobarextra.nfo";
                var extraFilePath = Path.Combine(_downloadDir, relativeSourcePath, extraFileName);

                SetupFilesUnderCommonDir(_downloadDir, cd1Track.Path, cd2Track.Path, extraFilePath);

                var decisions = new List<ImportDecision<LocalTrack>>
                {
                    new ImportDecision<LocalTrack>(cd1Track),
                    new ImportDecision<LocalTrack>(cd2Track),
                };

                Subject.ImportAlbumExtras(decisions);

                var expectedExtraPath = Path.Combine(_albumDir, relativeDestinationPath, extraFileName);

                Mocker.GetMock<IDiskTransferService>()
                  .Verify(x => x.TransferFile(
                      It.Is<string>(arg => arg.AsOsAgnostic() == extraFilePath.AsOsAgnostic()),
                      It.Is<string>(arg => arg.AsOsAgnostic() == expectedExtraPath.AsOsAgnostic()),
                      It.IsAny<TransferMode>(),
                      It.IsAny<bool>()),
                    Times.Once);
            }

            [Test]
            public void should_copy_multicd_nosubdir_extras_at_destination_root()
            {
                var cd1Destination = Path.Combine(_albumDir, "CD1");
                var cd2Destination = Path.Combine(_albumDir, "CD2");
                var cd1Track = NewTrack(_album, cd1Destination, "101 - Foo Track.flac", _downloadDir);
                var cd2Track = NewTrack(_album, cd2Destination, "201 - bonustrackbar.flac", _downloadDir);
                var extraFile = Path.Combine(_downloadDir, "album.jpg");

                SetupFilesUnderCommonDir(_downloadDir, cd1Track.Path, cd2Track.Path, extraFile);

                var decisions = new List<ImportDecision<LocalTrack>>
                {
                    new ImportDecision<LocalTrack>(cd1Track),
                    new ImportDecision<LocalTrack>(cd2Track),
                };
                Subject.ImportAlbumExtras(decisions);

                // assert
                var expectedExtraDestination = Path.Combine(_albumDir, "album.jpg");
                Mocker.GetMock<IDiskTransferService>()
                    .Verify(x => x.TransferFile(
                        It.Is<string>(arg => arg == extraFile),
                        It.Is<string>(arg => arg == expectedExtraDestination),
                        It.IsAny<TransferMode>(),
                        It.IsAny<bool>()));
            }
        }

        /// <summary>
        /// Set <paramref name="cfg"/> as the current naming configuration for the current test.
        /// </summary>
        /// <param name="cfg">The naming config to return from <see cref="INamingConfigService"/>.</param>
        private void SetupNamingConfig(NamingConfig cfg)
        {
            Mocker.GetMock<INamingConfigService>().Setup(x => x.GetConfig()).Returns(cfg);
        }

        /// <summary>
        /// Create a new track record with a given path and optional source dir for the download.
        /// </summary>
        /// <param name="album">Track album</param>
        /// <param name="trackDir">The directory of the track file in the Lidarr library dir.</param>
        /// <param name="trackFileName">File name.</param>
        /// <param name="downloadSourceDir">The source dir when the import is from a download. Pass null for track import.</param>
        private LocalTrack NewTrack(Album album, string trackDir, string trackFileName, string downloadSourceDir = null)
        {
            var sourcePath = Path.Combine(downloadSourceDir ?? trackDir, trackFileName);
            var destinationPath = Path.Combine(trackDir, trackFileName);
            return new LocalTrack
            {
                Artist = album.Artist,
                Album = album,
                Release = album.AlbumReleases.Value.First(),
                Tracks = new List<Track>
                {
                    new Track()
                    {
                        Album = album,
                        TrackFile = new LazyLoaded<TrackFile>(
                            new TrackFile { Album = _album, AlbumId = _album.Id, Path = destinationPath })
                    },
                },
                Path = sourcePath,
            };
        }

        private void SetupFilesUnderCommonDir(string rootDir, IEnumerable<string> filePath)
        {
            SetupFilesUnderCommonDir(rootDir, filePath.ToArray());
        }

        private void SetupFilesUnderCommonDir(string rootDir, params string[] filePaths)
        {
            Mocker.GetMock<IDiskProvider>()
                 .Setup(x => x.GetFiles(It.Is<string>(arg => arg.AsOsAgnostic() == rootDir.AsOsAgnostic()), true))
                 .Returns(filePaths);

            var fileGroups = filePaths.GroupBy(x => Path.GetDirectoryName(x))
                .OrderBy(p => p.Key.Length).ToArray();

            for (var i = 0; i < fileGroups.Length; i++)
            {
                var currentDir = fileGroups[i].Key;

                // current dir
                Mocker.GetMock<IDiskProvider>()
                    .Setup(x => x.GetFiles(It.Is<string>(arg => arg.AsOsAgnostic() == currentDir.AsOsAgnostic()), false))
                    .Returns(fileGroups[i]);

                // recursive search
                var subdirs = fileGroups[i..fileGroups.Length]
                    .Where(grp => grp.Key.StartsWith(currentDir));

                Mocker.GetMock<IDiskProvider>()
                    .Setup(x => x.GetFiles(It.Is<string>(arg => arg.AsOsAgnostic() == currentDir.AsOsAgnostic()), true))
                    .Returns(subdirs.SelectMany(f => f));
            }
        }
    }
}
