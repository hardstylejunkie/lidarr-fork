using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NLog;
using NzbDrone.Common;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Extras.Others;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Music;
using NzbDrone.Core.Organizer;

namespace NzbDrone.Core.Extras.Files
{
    public class AlbumExtraFileManager
    {
        private readonly IConfigService _configService;
        private readonly INamingConfigService _namingConfigService;
        private readonly IDiskTransferService _diskTransferService;
        private readonly IDiskProvider _diskProvider;
        private readonly IOtherExtraFileService _otherExtraFileService;
        private readonly Logger _logger;

        private static readonly Regex _albumDirRegex = new Regex(
            @"{Album.+?Title}.*?\/.*?track",
            RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(500));

        public AlbumExtraFileManager(
            IConfigService configService,
            INamingConfigService namingConfigService,
            IDiskTransferService diskTransferService,
            IDiskProvider diskProvider,
            IOtherExtraFileService otherExtraFileService,
            Logger logger)
        {
            _configService = configService;
            _namingConfigService = namingConfigService;
            _diskTransferService = diskTransferService;
            _diskProvider = diskProvider;
            _otherExtraFileService = otherExtraFileService;
            _logger = logger;
        }

        public IEnumerable<ExtraFile> ImportAlbumExtras(Artist artist, int albumId, IEnumerable<AlbumExtraFileImport> extraFileImports)
        {
            var namingConfig = _namingConfigService.GetConfig();
            if (!namingConfig.RenameTracks)
            {
                _logger.Debug($"File renaming is deactivated, skipping {extraFileImports.Count()} album extras");
                return new List<ExtraFile>();
            }

            var albumDirInStandardFormat = _albumDirRegex.IsMatch(namingConfig.StandardTrackFormat);
            if (!albumDirInStandardFormat)
            {
                _logger.Debug($"Track template does not include an album dir, skipping {extraFileImports.Count()} album extras");
                return new List<ExtraFile>();
            }

            var albumDirInMultiDiscFormat = _albumDirRegex.IsMatch(namingConfig.MultiDiscTrackFormat);
            if (!albumDirInMultiDiscFormat)
            {
                _logger.Debug($"Multi-disc template does not include an album dir, skipping {extraFileImports.Count()} album extras");
                return new List<ExtraFile>();
            }

            var failed = new List<string>();
            var result = new List<OtherExtraFile>();

            try
            {
                // one record per file: a file imported again keeps the one it has, and records it got twice before go
                var known = (_otherExtraFileService.GetFilesByArtist(artist.Id) ?? new List<OtherExtraFile>())
                    .GroupBy(x => x.RelativePath)
                    .ToDictionary(x => x.Key, x => x.OrderBy(f => f.Id).ToList());
                var taken = new HashSet<string>(PathEqualityComparer.Instance);
                var duplicates = new List<int>();

                foreach (var extraFileImport in extraFileImports)
                {
                    string destination;

                    try
                    {
                        destination = Transfer(extraFileImport, taken);
                    }
                    catch (Exception ex)
                    {
                        _logger.Warn(ex, "Couldn't import album extra {0}", extraFileImport.SourcePath);
                        failed.Add(Path.GetFileName(extraFileImport.SourcePath));
                        continue;
                    }

                    taken.Add(destination);

                    var relativePath = artist.Path.GetRelativePath(destination);
                    var records = known.GetValueOrDefault(relativePath) ?? new List<OtherExtraFile>();
                    var record = records.FirstOrDefault() ?? new OtherExtraFile
                    {
                        ArtistId = artist.Id,
                        TrackFileId = null,
                        RelativePath = relativePath,
                        Extension = Path.GetExtension(destination),
                    };

                    record.AlbumId = albumId;
                    result.Add(record);
                    duplicates.AddRange(records.Skip(1).Select(x => x.Id));
                }

                _otherExtraFileService.Upsert(result.ToList());

                if (duplicates.Any())
                {
                    _logger.Debug("Removing {0} duplicate records of album extras for '{1}'", duplicates.Count, artist.Name);
                    _otherExtraFileService.DeleteMany(duplicates);
                }
            }
            catch (Exception ex)
            {
                _logger.Error(ex, $"Failed to import {extraFileImports.Count()} album extra files for artist '{artist.CleanName}'");
                return new List<ExtraFile>();
            }

            if (failed.Any())
            {
                // the caller has to know: the download may be deleted after the import
                throw new IOException($"Album extras not imported: {string.Join(", ", failed)}");
            }

            return result;
        }

        public IEnumerable<ExtraFile> MoveFilesAfterRename(Artist artist, List<RenamedTrackFile> trackFiles)
        {
            var extraFiles = _otherExtraFileService.GetFilesByArtist(artist.Id);
            if (!extraFiles.Any())
            {
                return new List<ExtraFile>();
            }

            _logger.Debug($"Found {extraFiles.Count} extra files for artist '{artist.Name}'");

            var movedFiles = new List<OtherExtraFile>();

            try
            {
                // a file could get more than one record before 2026-12-24, and it can only move once
                var records = extraFiles.GroupBy(x => x.RelativePath).Select(x => x.OrderBy(f => f.Id).ToList()).ToList();

                foreach (var albumTracks in trackFiles.GroupBy(x => x.TrackFile.AlbumId))
                {
                    var albumRecords = records.Where(x => x.Any(f => f.AlbumId == albumTracks.Key)).ToList();
                    var albumFiles = MoveAlbumExtraFiles(artist, albumRecords.Select(x => x.First()).ToList(), albumTracks.ToList());

                    if (albumFiles.Any())
                    {
                        _otherExtraFileService.Upsert(albumFiles);
                    }

                    var duplicates = albumRecords.SelectMany(x => x.Skip(1)).Select(x => x.Id).ToList();

                    if (duplicates.Any())
                    {
                        _otherExtraFileService.DeleteMany(duplicates);
                        albumRecords.ForEach(x => x.RemoveRange(1, x.Count - 1));
                    }

                    movedFiles.AddRange(albumFiles);
                }
            }
            catch (Exception ex)
            {
                _logger.Error(ex, $"Moving album extras for artist '{artist.Name}' failed");
                return movedFiles;
            }

            _logger.Info($"Moved {movedFiles.Count} extra files on rename for '{artist.Name}'");

            return movedFiles;
        }

        // Returns where the file is now
        private string Transfer(AlbumExtraFileImport extraFileImport, HashSet<string> taken)
        {
            var source = extraFileImport.SourcePath;

            if (source.PathEquals(extraFileImport.DestinationPath))
            {
                return extraFileImport.DestinationPath;
            }

            var (destination, present) = FindDestination(source, extraFileImport.DestinationPath, taken);

            if (!present)
            {
                _diskProvider.CreateFolder(_diskProvider.GetParentFolder(destination));
                _diskTransferService.TransferFile(source, destination, _configService.CopyUsingHardlinks ? TransferMode.HardLinkOrCopy : TransferMode.Copy);
            }

            return destination;
        }

        // Never over another file: two discs can both have an "eac.log", and an album folder may already hold a cover of its
        // own. The second one gets the name of the folder it came from. Present: the same file is there already.
        private (string Destination, bool Present) FindDestination(string source, string destination, HashSet<string> taken)
        {
            var wanted = destination;
            var origin = Path.GetFileName(Path.GetDirectoryName(source));

            for (var i = 1; taken.Contains(destination) || _diskProvider.FileExists(destination); i++)
            {
                if (!taken.Contains(destination) && FileContent.IsSame(source, destination))
                {
                    return (destination, true);
                }

                destination = Path.Combine(Path.GetDirectoryName(wanted), GetNameWithOrigin(origin, Path.GetFileName(wanted), i));
            }

            return (destination, false);
        }

        // "CD2 - eac.log", shortened to what a file system takes: 255 bytes, and the name of a download can have nearly as many
        private static string GetNameWithOrigin(string origin, string name, int number)
        {
            const int limit = 255;

            var middle = number == 1 ? " - " : $" ({number}) - ";
            var extension = Path.GetExtension(name);
            var stem = Path.GetFileNameWithoutExtension(name);

            // at least a bit of the origin stays, then as much of the name as fits, then the rest of the origin
            stem = stem.Truncate(limit - middle.Length - extension.GetByteCount() - Math.Min(origin.GetByteCount(), 40)).TrimEnd();
            origin = origin.Truncate(limit - middle.Length - extension.GetByteCount() - stem.GetByteCount()).TrimEnd();

            return $"{origin}{middle}{stem}{extension}";
        }

        // Album extras follow the tracks they were next to. Returns the files that have moved; one that can't stays where it is,
        // with a record that says so.
        private List<OtherExtraFile> MoveAlbumExtraFiles(Artist artist, List<OtherExtraFile> extraFiles, List<RenamedTrackFile> renamedTracks)
        {
            var movedFiles = new List<OtherExtraFile>();
            var movedDirs = GetMovedDirs(artist, renamedTracks);

            foreach (var extraFile in extraFiles)
            {
                var oldPath = Path.Combine(artist.Path, extraFile.RelativePath);
                var movedDir = movedDirs.FirstOrDefault(x => x.OldDir.IsParentPath(oldPath));

                if (movedDir.OldDir == null || movedDir.OldDir.PathEquals(movedDir.NewDir))
                {
                    continue;
                }

                try
                {
                    var (newPath, present) = FindDestination(oldPath, Path.Combine(movedDir.NewDir, movedDir.OldDir.GetRelativePath(oldPath)), new HashSet<string>());

                    if (present)
                    {
                        _logger.Debug("Not moving {0}, {1} is the same file", oldPath, newPath);
                        continue;
                    }

                    _diskProvider.CreateFolder(_diskProvider.GetParentFolder(newPath));
                    _diskProvider.MoveFile(oldPath, newPath);

                    extraFile.RelativePath = artist.Path.GetRelativePath(newPath);
                    movedFiles.Add(extraFile);
                }
                catch (Exception ex)
                {
                    _logger.Warn(ex, "Couldn't move album extra {0}", oldPath);
                }
            }

            return movedFiles;
        }

        // Where the folders of the renamed tracks went, the deepest first
        private List<(string OldDir, string NewDir)> GetMovedDirs(Artist artist, List<RenamedTrackFile> renamedTracks)
        {
            var dirs = renamedTracks
                .Select(x => (OldDir: _diskProvider.GetParentFolder(x.PreviousPath), NewDir: _diskProvider.GetParentFolder(x.TrackFile.Path)))
                .Where(x => artist.Path.IsParentPath(x.OldDir) && artist.Path.IsParentPath(x.NewDir))
                .GroupBy(x => x.OldDir)
                .Select(x => x.GroupBy(d => d.NewDir).OrderByDescending(d => d.Count()).First().First())
                .OrderByDescending(x => x.OldDir.Length)
                .ToList();

            // the album folder above the disc folders
            var oldParents = dirs.Select(x => x.OldDir.GetParentPath()).Distinct().ToList();
            var newParents = dirs.Select(x => x.NewDir.GetParentPath()).Distinct().ToList();

            if (dirs.Select(x => x.NewDir).Distinct().Count() > 1 && oldParents.Count == 1 && newParents.Count == 1 &&
                artist.Path.IsParentPath(oldParents.Single()) && artist.Path.IsParentPath(newParents.Single()))
            {
                dirs.Add((oldParents.Single(), newParents.Single()));
            }

            return dirs;
        }
    }
}
