using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NLog;
using NzbDrone.Common;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.Instrumentation.Extensions;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.Download;
using NzbDrone.Core.Extras;
using NzbDrone.Core.History;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Music;
using NzbDrone.Core.Music.Commands;
using NzbDrone.Core.Music.Events;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.RootFolders;

namespace NzbDrone.Core.MediaFiles.TrackImport
{
    public interface IImportApprovedTracks
    {
        List<ImportResult> Import(List<ImportDecision<LocalTrack>> decisions, bool replaceExisting, DownloadClientItem downloadClientItem = null, ImportMode importMode = ImportMode.Auto);
    }

    public class ImportApprovedTracks : IImportApprovedTracks
    {
        private readonly IUpgradeMediaFiles _trackFileUpgrader;
        private readonly IMediaFileService _mediaFileService;
        private readonly IAudioTagService _audioTagService;
        private readonly ITrackService _trackService;
        private readonly IArtistService _artistService;
        private readonly IAddArtistService _addArtistService;
        private readonly IAlbumService _albumService;
        private readonly IRefreshAlbumService _refreshAlbumService;
        private readonly IRootFolderService _rootFolderService;
        private readonly IRecycleBinProvider _recycleBinProvider;
        private readonly IExtraService _extraService;
        private readonly IDiskProvider _diskProvider;
        private readonly IHistoryService _historyService;
        private readonly IEventAggregator _eventAggregator;
        private readonly IManageCommandQueue _commandQueueManager;
        private readonly IAlbumFolderService _albumFolderService;
        private readonly Logger _logger;

        public ImportApprovedTracks(IUpgradeMediaFiles trackFileUpgrader,
                                    IMediaFileService mediaFileService,
                                    IAudioTagService audioTagService,
                                    ITrackService trackService,
                                    IArtistService artistService,
                                    IAddArtistService addArtistService,
                                    IAlbumService albumService,
                                    IRefreshAlbumService refreshAlbumService,
                                    IRootFolderService rootFolderService,
                                    IRecycleBinProvider recycleBinProvider,
                                    IExtraService extraService,
                                    IDiskProvider diskProvider,
                                    IHistoryService historyService,
                                    IEventAggregator eventAggregator,
                                    IManageCommandQueue commandQueueManager,
                                    IAlbumFolderService albumFolderService,
                                    Logger logger)
        {
            _trackFileUpgrader = trackFileUpgrader;
            _mediaFileService = mediaFileService;
            _audioTagService = audioTagService;
            _trackService = trackService;
            _artistService = artistService;
            _addArtistService = addArtistService;
            _albumService = albumService;
            _refreshAlbumService = refreshAlbumService;
            _rootFolderService = rootFolderService;
            _recycleBinProvider = recycleBinProvider;
            _extraService = extraService;
            _diskProvider = diskProvider;
            _historyService = historyService;
            _eventAggregator = eventAggregator;
            _commandQueueManager = commandQueueManager;
            _albumFolderService = albumFolderService;
            _logger = logger;
        }

        public List<ImportResult> Import(List<ImportDecision<LocalTrack>> decisions, bool replaceExisting, DownloadClientItem downloadClientItem = null, ImportMode importMode = ImportMode.Auto)
        {
            var importResults = new List<ImportResult>();
            var addedArtists = new List<Artist>();

            var albumDecisions = decisions.Where(e => e.Item.Album != null && e.Approved)
                .GroupBy(e => e.Item.Album.ForeignAlbumId).ToList();

            // homelab fork: one album after the other, each of them completely (files, database, events), so what goes wrong
            // with one can't leave another half done
            var iDecision = 1;
            foreach (var albumDecision in albumDecisions)
            {
                _logger.ProgressInfo($"Importing album {iDecision++}/{albumDecisions.Count}");

                var decisionList = albumDecision.ToList();

                try
                {
                    if (EnsureArtistAdded(decisionList, addedArtists) == null || EnsureAlbumAdded(decisionList) == null)
                    {
                        // failed to add the artist or the album, carry on with the next one
                        continue;
                    }

                    importResults.AddRange(ImportAlbum(decisionList, replaceExisting, downloadClientItem, importMode));
                }
                catch (Exception e)
                {
                    _logger.Error(e, "Couldn't import {0}", decisionList.First().Item.Album);
                    importResults.AddRange(decisionList.Where(x => x.Approved).Select(x => new ImportResult(x, $"Failed to import: {e.Message}")));
                }
            }

            importResults.AddRange(decisions.Where(x => x.Approved && x.Item.Album == null).Select(x => new ImportResult(x, "Failed to import track, no album")));

            // Adding all the rejected decisions
            importResults.AddRange(decisions.Where(c => !c.Approved)
                                            .Select(d => new ImportResult(d, d.Rejections.Select(r => r.Reason).ToArray())));

            // Refresh any artists we added
            if (addedArtists.Any())
            {
                _commandQueueManager.Push(new BulkRefreshArtistCommand(addedArtists.Select(x => x.Id).ToList(), true));
            }

            return importResults;
        }

        // The order matters: files first, then the database in one step, and only then does anything old go away. Until the
        // database has accepted it, everything can be put back.
        private List<ImportResult> ImportAlbum(List<ImportDecision<LocalTrack>> decisions, bool replaceExisting, DownloadClientItem downloadClientItem, ImportMode importMode)
        {
            var artist = decisions.First().Item.Artist;
            var album = decisions.First().Item.Album;
            var release = decisions.First().Item.Release;
            var plan = PlanImport(album, release, decisions, replaceExisting);

            if (plan == null)
            {
                // the decisions are rejected and say why
                return new List<ImportResult>();
            }

            _logger.Debug("Importing {0} files into {1} [{2} tracks], replacing {3}", plan.Selected.Count, release, release.TrackCount, plan.Replaced.Count);

            var files = new AlbumImportFiles(_diskProvider, _recycleBinProvider, _logger);
            var importedTracks = new List<ImportedTrack>();
            var errors = new Dictionary<ImportDecision<LocalTrack>, string>();
            string failure = null;

            try
            {
                PlanAlbumFolder(plan);
                plan.Replaced.ForEach(files.SetAside);

                foreach (var decision in plan.Selected)
                {
                    var trackFile = CreateTrackFile(decision.Item, plan, downloadClientItem);

                    try
                    {
                        importedTracks.Add(ImportTrack(decision, trackFile, plan, files, downloadClientItem, importMode));
                    }
                    catch (Exception e)
                    {
                        errors.Add(decision, HandleTrackFailure(e, decision.Item, downloadClientItem));

                        if (plan.AllOrNothing)
                        {
                            failure = "another track of the album failed";
                            break;
                        }

                        // it may have failed after the transfer
                        errors[decision] = string.Join(", ", files.TakeBack(trackFile, artist.Path).Prepend(errors[decision]));
                    }
                }

                if (failure == null && importedTracks.Any())
                {
                    // Without the tracks that failed, but never fewer than there were (or than the user agreed to)
                    var tracksWithFiles = Math.Max(plan.TracksWithFiles - errors.Keys.Sum(x => x.Item.Tracks.Count), plan.MinimumTracksWithFiles);

                    _mediaFileService.CommitImport(release, plan.Replaced, importedTracks.Select(x => x.TrackFile).ToList(), tracksWithFiles);
                }
            }
            catch (Exception e)
            {
                _logger.Info(e, "Couldn't import {0}: {1}", album, e.Message);
                failure = e.Message;
            }

            if (failure != null)
            {
                return UndoImport(artist, album, plan, files, errors, failure);
            }

            var results = plan.Selected.Select(x => errors.TryGetValue(x, out var error) ? new ImportResult(x, error) : new ImportResult(x))
                .Concat(plan.Skipped.Select(x => new ImportResult(x, "Track has already been imported")))
                .ToList();

            if (importedTracks.Any())
            {
                try
                {
                    FinishImport(artist, release, files, importedTracks, results, replaceExisting, downloadClientItem);
                }
                catch (Exception e)
                {
                    _logger.Error(e, "{0} is imported, but not everything that follows could be done", album);
                }
            }

            return results;
        }

        // What an import will do, worked out before it touches anything. Null when it would cost tracks.
        private ImportPlan PlanImport(Album album, AlbumRelease release, List<ImportDecision<LocalTrack>> decisions, bool replaceExisting)
        {
            // Two editions of an album in one download: only one can be its release
            var otherReleases = decisions.Where(x => !x.Item.ExistingFile && x.Item.Release?.Id != release.Id).ToList();
            otherReleases.ForEach(x => x.Reject(new Rejection("Another release of this album is being imported")));

            var plan = new ImportPlan();
            var importedTrackIds = new HashSet<int>();

            foreach (var decision in decisions.Except(otherReleases)
                                              .OrderBy(x => x.Item.Tracks.Select(track => track.AbsoluteTrackNumber).MinOrDefault())
                                              .ThenByDescending(x => x.Item.Size)
                                              .ThenByDescending(x => x.Item.Quality, new QualityModelComparer(decisions.First().Item.Artist.QualityProfile)))
            {
                // check if already imported
                if (decision.Item.Tracks.Any(x => importedTrackIds.Contains(x.Id)))
                {
                    plan.Skipped.Add(decision);
                    continue;
                }

                plan.Selected.Add(decision);
                importedTrackIds.UnionWith(decision.Item.Tracks.Select(x => x.Id));
            }

            var importedToRelease = plan.Selected.Where(x => x.Item.Release?.Id == release.Id).SelectMany(x => x.Item.Tracks).Select(x => x.Id).Distinct().Count();

            // Only library files that are matched anew, by a scan or by hand: no file moves and none is replaced
            if (!replaceExisting && decisions.All(x => x.Item.ExistingFile))
            {
                plan.TracksWithFiles = importedToRelease;
                return plan;
            }

            var currentRelease = album.AlbumReleases?.Value?.FirstOrDefault(x => x.Monitored);
            var currentFiles = _mediaFileService.GetFilesByAlbum(album.Id);
            var currentFileIds = currentFiles.Select(x => x.Id).ToHashSet();
            var releaseTracks = GetTracksWithFiles(release);

            plan.SwitchesRelease = currentRelease?.Id != release.Id;

            // Of the files there are, those of the tracks this import brings are replaced. A release switch with "replace"
            // replaces all of them. One that also holds a track this import doesn't bring has to stay, and so does a library
            // file that is being matched anew.
            var importedPaths = plan.Selected.Where(x => x.Item.ExistingFile).Select(x => x.Item.Path).ToHashSet(PathEqualityComparer.Instance);
            var tracksToReplace = plan.Selected.Where(x => !x.Item.ExistingFile).SelectMany(x => x.Item.Tracks).Where(x => x.TrackFileId > 0).ToList();
            var filesToKeep = releaseTracks.Where(x => !importedTrackIds.Contains(x.Id)).Select(x => x.TrackFileId).ToHashSet();

            plan.Replaced = currentFiles.Where(x => replaceExisting || tracksToReplace.Any(t => t.TrackFileId == x.Id))
                .Concat(tracksToReplace.Select(x => x.TrackFile?.Value).Where(x => x != null))
                .DistinctBy(x => x.Id)
                .Where(x => !filesToKeep.Contains(x.Id) && !importedPaths.Contains(x.Path))
                .ToList();

            var tracksBefore = (plan.SwitchesRelease ? GetTracksWithFiles(currentRelease) : releaseTracks).Where(x => currentFileIds.Contains(x.TrackFileId)).ToList();
            var rematchedFileIds = currentFiles.Where(x => importedPaths.Contains(x.Path)).Select(x => x.Id).ToHashSet();
            var tracksKept = plan.SwitchesRelease ? 0 : tracksBefore.Count(x => !importedTrackIds.Contains(x.Id) && !rematchedFileIds.Contains(x.TrackFileId));

            plan.TracksWithFiles = importedToRelease + tracksKept;
            plan.MinimumTracksWithFiles = Math.Min(plan.TracksWithFiles, tracksBefore.Count);
            plan.AllOrNothing = plan.Replaced.Any() || (plan.SwitchesRelease && currentFiles.Any());

            // Files of a download may have been rejected one by one since the album was accepted. With "Replace existing files"
            // ticked in a manual import the user has decided.
            if (plan.TracksWithFiles < tracksBefore.Count && !plan.Selected.All(x => x.Item.ReplaceConfirmed))
            {
                RejectAlbum(album, decisions, $"Would replace {tracksBefore.Count} tracks with {plan.TracksWithFiles}");
                return null;
            }

            // Two files chosen by hand for one track, and one of them was to bring another track as well
            if (plan.AllOrNothing && plan.Skipped.SelectMany(x => x.Item.Tracks).Any(x => !importedTrackIds.Contains(x.Id)))
            {
                RejectAlbum(album, decisions, "Two files are chosen for the same track, so another chosen track would not be imported");
                return null;
            }

            return plan;
        }

        private List<Track> GetTracksWithFiles(AlbumRelease release)
        {
            var tracks = release == null ? null : _trackService.GetTracksByRelease(release.Id);

            return tracks?.Where(x => x.TrackFileId > 0).ToList() ?? new List<Track>();
        }

        private void RejectAlbum(Album album, List<ImportDecision<LocalTrack>> decisions, string reason)
        {
            _logger.Warn("Not importing {0}: {1}", album, reason);
            decisions.Where(x => x.Approved).ToList().ForEach(x => x.Reject(new Rejection(reason)));
        }

        // One album, one folder (AlbumFolderService). Decided once per album before any file moves; the files this import
        // replaces don't count, so a full-album upgrade still gets a folder of its own
        private void PlanAlbumFolder(ImportPlan plan)
        {
            var newTracks = plan.Selected.Select(x => x.Item).Where(x => !x.ExistingFile).ToList();

            if (newTracks.Empty())
            {
                return;
            }

            var folder = plan.SwitchesRelease ? null : _albumFolderService.GetKeptFolder(newTracks.First().Artist, newTracks.First().Album.Id, newTracks.SelectMany(x => x.Tracks).Select(x => x.Id).ToHashSet());

            folder ??= _albumFolderService.GetNewFolder(newTracks);
            newTracks.ForEach(x => x.KeptAlbumFolder = folder);
        }

        private TrackFile CreateTrackFile(LocalTrack localTrack, ImportPlan plan, DownloadClientItem downloadClientItem)
        {
            // set album releases and artist to speed up firing the TrackImported events
            // (otherwise they'll be retrieved from the DB for each track)
            if (!localTrack.Album.AlbumReleases.IsLoaded)
            {
                localTrack.Album.AlbumReleases = plan.Selected.First().Item.Album.AlbumReleases.Value;
            }

            localTrack.Album.Artist = localTrack.Artist;

            foreach (var track in localTrack.Tracks)
            {
                track.Artist = localTrack.Artist;
                track.AlbumRelease = localTrack.Release;
                track.Album = localTrack.Album;
            }

            var trackFile = new TrackFile
            {
                Path = localTrack.Path.CleanFilePath(),
                Size = localTrack.Size,
                Modified = localTrack.Modified,
                DateAdded = DateTime.UtcNow,
                ReleaseGroup = localTrack.ReleaseGroup,
                Quality = localTrack.Quality,
                MediaInfo = localTrack.FileTrackInfo.MediaInfo,
                AlbumId = localTrack.Album.Id,
                Artist = localTrack.Artist,
                Album = localTrack.Album,
                Tracks = localTrack.Tracks
            };

            if (downloadClientItem?.DownloadId.IsNotNullOrWhiteSpace() == true)
            {
                var grabHistory = _historyService.FindByDownloadId(downloadClientItem.DownloadId)
                    .OrderByDescending(h => h.Date)
                    .FirstOrDefault(h => h.EventType == EntityHistoryEventType.Grabbed);

                if (Enum.TryParse(grabHistory?.Data.GetValueOrDefault("indexerFlags"), true, out IndexerFlags flags))
                {
                    trackFile.IndexerFlags = flags;
                }
            }
            else
            {
                trackFile.IndexerFlags = localTrack.IndexerFlags;
            }

            return trackFile;
        }

        private ImportedTrack ImportTrack(ImportDecision<LocalTrack> decision, TrackFile trackFile, ImportPlan plan, AlbumImportFiles files, DownloadClientItem downloadClientItem, ImportMode importMode)
        {
            var localTrack = decision.Item;

            if (localTrack.ExistingFile)
            {
                // The file keeps its row, and with it the lyrics and whatever else belongs to it
                var row = _mediaFileService.GetFileWithPath(trackFile.Path);

                if (row != null)
                {
                    trackFile.Id = row.Id;
                    trackFile.SceneName = row.SceneName;
                    trackFile.OriginalFilePath = row.OriginalFilePath;
                    trackFile.DateAdded = row.AlbumId > 0 ? row.DateAdded : trackFile.DateAdded;
                }

                return new ImportedTrack(decision, trackFile);
            }

            bool copyOnly;
            switch (importMode)
            {
                default:
                case ImportMode.Auto:
                    copyOnly = downloadClientItem is { CanMoveFiles: false };
                    break;
                case ImportMode.Move:
                    copyOnly = false;
                    break;
                case ImportMode.Copy:
                    copyOnly = true;
                    break;
            }

            trackFile.SceneName = localTrack.SceneName;
            trackFile.OriginalFilePath = GetOriginalFilePath(downloadClientItem, localTrack);

            var importedTrack = new ImportedTrack(decision, trackFile)
            {
                CopyOnly = copyOnly,
                OldFiles = plan.Replaced.Where(x => localTrack.Tracks.Any(t => t.TrackFileId == x.Id)).ToList()
            };

            // The plan has taken care of the files these tracks have now, the upgrader must not remove them
            plan.Detach(localTrack.Tracks);
            files.AddIncoming(trackFile, copyOnly);

            _trackFileUpgrader.UpgradeTrackFile(trackFile, localTrack, copyOnly);

            return importedTrack;
        }

        private string HandleTrackFailure(Exception e, LocalTrack localTrack, DownloadClientItem downloadClientItem)
        {
            _logger.Warn(e, "Couldn't import track " + localTrack);

            if (e is RootFolderNotFoundException or UnauthorizedAccessException or RecycleBinException)
            {
                _eventAggregator.PublishEvent(new TrackImportFailedEvent(e, localTrack, !localTrack.ExistingFile, downloadClientItem));
            }

            return e switch
            {
                RootFolderNotFoundException => "Failed to import track, Root folder missing.",
                DestinationAlreadyExistsException => "Failed to import track, Destination already exists.",
                UnauthorizedAccessException => "Failed to import track, Permissions error",
                RecycleBinException => "Failed to import track, unable to move existing file to the Recycle Bin.",
                _ => "Failed to import track"
            };
        }

        // The database still has the album as it was, so only the files have to go back
        private List<ImportResult> UndoImport(Artist artist, Album album, ImportPlan plan, AlbumImportFiles files, Dictionary<ImportDecision<LocalTrack>, string> errors, string failure)
        {
            var (restored, notes) = files.PutBack(artist.Path);
            var message = $"Not imported, {failure}.";

            plan.Reattach();

            if (plan.Replaced.Any())
            {
                message += restored ? " The existing files were kept." : " Not all existing files could be put back.";
            }

            if (notes.Any())
            {
                message += $" {string.Join(", ", notes)}";
            }

            _logger.Info("{0}: {1}", album, message);

            return plan.Selected.Concat(plan.Skipped)
                .Select(x => errors.TryGetValue(x, out var error) ? new ImportResult(x, error, message) : new ImportResult(x, message))
                .ToList();
        }

        // The import is in the database: from here on nothing can fail it any more
        private void FinishImport(Artist artist, AlbumRelease release, AlbumImportFiles files, List<ImportedTrack> importedTracks, List<ImportResult> results, bool replaceExisting, DownloadClientItem downloadClientItem)
        {
            files.RecycleReplaced(_diskProvider.GetParentFolder(artist.Path));

            foreach (var importedTrack in importedTracks)
            {
                var localTrack = importedTrack.LocalTrack;
                var trackFile = importedTrack.TrackFile;

                foreach (var albumRelease in localTrack.Album.AlbumReleases.Value)
                {
                    albumRelease.Monitored = albumRelease.Id == release.Id;
                }

                // the file too: the track may still hold the one it had before, and album extras go where the file is
                localTrack.Tracks.ForEach(x =>
                {
                    x.TrackFileId = trackFile.Id;
                    x.TrackFile = trackFile;
                });

                if (localTrack.ExistingFile)
                {
                    WriteTags(trackFile);
                    continue;
                }

                try
                {
                    _extraService.ImportTrack(localTrack, trackFile, importedTrack.CopyOnly);
                }
                catch (Exception e)
                {
                    _logger.Warn(e, "Couldn't import the extra files of {0}", localTrack);
                    results.First(x => x.ImportDecision == importedTrack.Decision).ExtrasError = e.Message;
                }
            }

            foreach (var importedTrack in importedTracks)
            {
                _eventAggregator.PublishEvent(new TrackImportedEvent(importedTrack.LocalTrack, importedTrack.TrackFile, importedTrack.OldFiles, !importedTrack.LocalTrack.ExistingFile, downloadClientItem));
            }

            var album = _albumService.GetAlbum(importedTracks.First().LocalTrack.Album.Id);

            if (album == null)
            {
                return;
            }

            // Deliberately don't put in the old album since we don't want to trigger an ArtistScan.
            _eventAggregator.PublishEvent(new AlbumEditedEvent(album, album));

            // best effort: the tracks are already in place, so a failure here must not fail the import or
            // skip the AlbumImportedEvent below
            try
            {
                _extraService.ImportAlbumExtras(importedTracks.Select(x => x.Decision).ToList());
            }
            catch (Exception e)
            {
                _logger.Warn(e, "Couldn't import album extras for {0}", album);
                results.First(x => x.Result == ImportResultType.Imported).ExtrasError = e.Message;
            }

            _eventAggregator.PublishEvent(new AlbumImportedEvent(
                artist,
                album,
                release,
                importedTracks.Select(x => x.TrackFile).ToList(),
                importedTracks.SelectMany(x => x.OldFiles).DistinctBy(x => x.Id).ToList(),
                replaceExisting,
                downloadClientItem));
        }

        private void WriteTags(TrackFile trackFile)
        {
            try
            {
                _audioTagService.WriteTags(trackFile, false);
            }
            catch (InvalidOperationException ex)
            {
                _logger.Warn(ex, "Failed to write tags for {0}: {1}. Try refreshing the artist to fix missing information.", trackFile.Path, ex.Message);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Unexpected error writing tags for existing track file {0}", trackFile.Path);
            }
        }

        private Artist EnsureArtistAdded(List<ImportDecision<LocalTrack>> decisions, List<Artist> addedArtists)
        {
            var artist = decisions.First().Item.Artist;

            if (artist.Id == 0)
            {
                var dbArtist = _artistService.FindById(artist.ForeignArtistId);

                if (dbArtist == null)
                {
                    _logger.Debug($"Adding remote artist {artist}");
                    var rootFolder = _rootFolderService.GetBestRootFolder(decisions.First().Item.Path);

                    artist.RootFolderPath = rootFolder.Path;
                    artist.MetadataProfileId = rootFolder.DefaultMetadataProfileId;
                    artist.QualityProfileId = rootFolder.DefaultQualityProfileId;
                    artist.Monitored = rootFolder.DefaultMonitorOption != MonitorTypes.None;
                    artist.MonitorNewItems = rootFolder.DefaultNewItemMonitorOption;
                    artist.Tags = rootFolder.DefaultTags;
                    artist.AddOptions = new AddArtistOptions
                    {
                        SearchForMissingAlbums = false,
                        Monitored = artist.Monitored,
                        Monitor = rootFolder.DefaultMonitorOption
                    };

                    try
                    {
                        dbArtist = _addArtistService.AddArtist(artist, false);
                        addedArtists.Add(dbArtist);
                    }
                    catch (Exception e)
                    {
                        _logger.Error(e, "Failed to add artist {0}", artist);
                        foreach (var decision in decisions)
                        {
                            decision.Reject(new Rejection("Failed to add missing artist", RejectionType.Temporary));
                        }

                        return null;
                    }
                }

                // Put in the newly loaded artist
                foreach (var decision in decisions)
                {
                    decision.Item.Artist = dbArtist;
                    decision.Item.Album.Artist = dbArtist;
                    decision.Item.Album.ArtistMetadataId = dbArtist.ArtistMetadataId;
                }

                artist = dbArtist;
            }

            return artist;
        }

        private Album EnsureAlbumAdded(List<ImportDecision<LocalTrack>> decisions)
        {
            var album = decisions.First().Item.Album;

            if (album.Id == 0)
            {
                var dbAlbum = _albumService.FindById(album.ForeignAlbumId);

                if (dbAlbum == null)
                {
                    _logger.Debug($"Adding remote album {album}");
                    try
                    {
                        album.Monitored = album.Artist.Value.Monitored;
                        album.Added = DateTime.UtcNow;
                        _albumService.InsertMany(new List<Album> { album });
                        _refreshAlbumService.RefreshAlbumInfo(album, new List<Album> { album }, false);
                        dbAlbum = _albumService.FindById(album.ForeignAlbumId);
                    }
                    catch (Exception e)
                    {
                        _logger.Error(e, "Failed to add album {0}", album);
                        RejectAlbum(decisions);

                        return null;
                    }
                }

                var release = dbAlbum.AlbumReleases.Value.ExclusiveOrDefault(x => x.ForeignReleaseId == decisions.First().Item.Release.ForeignReleaseId);
                if (release == null)
                {
                    RejectAlbum(decisions);
                    return null;
                }

                // Populate the new DB album
                foreach (var decision in decisions)
                {
                    decision.Item.Album = dbAlbum;
                    decision.Item.Release = release;
                    var trackIds = decision.Item.Tracks.Select(x => x.ForeignTrackId).ToList();
                    decision.Item.Tracks = release.Tracks.Value.Where(x => trackIds.Contains(x.ForeignTrackId)).ToList();
                }
            }

            return album;
        }

        private void RejectAlbum(List<ImportDecision<LocalTrack>> decisions)
        {
            foreach (var decision in decisions)
            {
                decision.Reject(new Rejection("Failed to add missing album", RejectionType.Temporary));
            }
        }

        private string GetOriginalFilePath(DownloadClientItem downloadClientItem, LocalTrack localTrack)
        {
            var path = localTrack.Path;

            if (downloadClientItem != null && !downloadClientItem.OutputPath.IsEmpty)
            {
                var outputDirectory = downloadClientItem.OutputPath.Directory.ToString();

                if (outputDirectory.IsParentPath(path))
                {
                    return outputDirectory.GetRelativePath(path);
                }
            }

            var folderEpisodeInfo = localTrack.FolderAlbumInfo;

            if (folderEpisodeInfo != null)
            {
                var folderPath = path.GetAncestorPath(folderEpisodeInfo.ReleaseTitle);

                if (folderPath != null)
                {
                    return folderPath.GetParentPath().GetRelativePath(path);
                }
            }

            var parentPath = path.GetParentPath();
            var grandparentPath = parentPath.GetParentPath();

            if (grandparentPath != null)
            {
                return grandparentPath.GetRelativePath(path);
            }

            return Path.GetFileName(path);
        }

        private class ImportPlan
        {
            private readonly Dictionary<Track, int> _detached = new Dictionary<Track, int>(ReferenceEqualityComparer.Instance);

            public List<ImportDecision<LocalTrack>> Selected { get; } = new List<ImportDecision<LocalTrack>>();
            public List<ImportDecision<LocalTrack>> Skipped { get; } = new List<ImportDecision<LocalTrack>>();
            public List<TrackFile> Replaced { get; set; } = new List<TrackFile>();
            public bool SwitchesRelease { get; set; }

            // there is something to lose: when one track fails the album stays as it was
            public bool AllOrNothing { get; set; }

            // tracks of the release that have a file afterwards
            public int TracksWithFiles { get; set; }
            public int MinimumTracksWithFiles { get; set; }

            public void Detach(List<Track> tracks)
            {
                foreach (var track in tracks)
                {
                    _detached.TryAdd(track, track.TrackFileId);
                    track.TrackFileId = 0;
                }
            }

            public void Reattach()
            {
                foreach (var (track, trackFileId) in _detached)
                {
                    track.TrackFileId = trackFileId;
                }
            }
        }

        private class ImportedTrack
        {
            public ImportedTrack(ImportDecision<LocalTrack> decision, TrackFile trackFile)
            {
                Decision = decision;
                TrackFile = trackFile;
            }

            public ImportDecision<LocalTrack> Decision { get; }
            public LocalTrack LocalTrack => Decision.Item;
            public TrackFile TrackFile { get; }
            public List<TrackFile> OldFiles { get; set; } = new List<TrackFile>();
            public bool CopyOnly { get; set; }
        }
    }
}
