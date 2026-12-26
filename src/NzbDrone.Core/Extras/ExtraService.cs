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
using NzbDrone.Core.Extras.Files;
using NzbDrone.Core.Extras.Others;
using NzbDrone.Core.MediaCover;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.MediaFiles.TrackImport;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.Extras
{
    public interface IExtraService
    {
        void ImportTrack(LocalTrack localTrack, TrackFile trackFile, bool isReadOnly);
        void ImportAlbumExtras(List<ImportDecision<LocalTrack>> importedTracks);
    }

    public class ExtraService : IExtraService,
                                IHandle<MediaCoversUpdatedEvent>,
                                IHandle<TrackFolderCreatedEvent>,
                                IHandle<ArtistScannedEvent>,
                                IHandle<ArtistRenamedEvent>
    {
        // Folders a release has besides its tracks: "Scans", "Artwork (600 dpi)", "CD2", "Logs"
        private static readonly Regex ReleaseSubfolderRegex = new Regex(@"(?<![a-z])(?:scans?|art|artworks?|covers?|booklets?|images?|pics?|pictures?|photos?|inlays?|inserts?|sleeves?|cd|dis[ck]|dvd|vinyl|side|logs?|cues?|extras?|bonus|info|nfo|docs?|proofs?|samples?|lyrics|videos?|playlists?|checksums?)(?![a-z])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly IMediaFileService _mediaFileService;
        private readonly IAlbumService _albumService;
        private readonly ITrackService _trackService;
        private readonly IDiskProvider _diskProvider;
        private readonly IConfigService _configService;
        private readonly List<IManageExtraFiles> _extraFileManagers;
        private readonly AlbumExtraFileManager _albumExtraManager;
        private readonly Logger _logger;

        public ExtraService(IMediaFileService mediaFileService,
                            IAlbumService albumService,
                            ITrackService trackService,
                            IDiskProvider diskProvider,
                            IConfigService configService,
                            IEnumerable<IManageExtraFiles> extraFileManagers,
                            AlbumExtraFileManager albumExtraManager,
                            Logger logger)
        {
            _mediaFileService = mediaFileService;
            _albumService = albumService;
            _trackService = trackService;
            _diskProvider = diskProvider;
            _configService = configService;
            _extraFileManagers = extraFileManagers.OrderBy(e => e.Order).ToList();
            _albumExtraManager = albumExtraManager;
            _logger = logger;
        }

        public void ImportAlbumExtras(List<ImportDecision<LocalTrack>> importedTracks)
        {
            if (!_configService.ImportExtraFiles)
            {
                return;
            }

            importedTracks = importedTracks.Where(x => x.Item.Tracks.Any() && x.Item.Tracks.All(t => t.TrackFile?.Value != null)).ToList();

            if (!importedTracks.Any())
            {
                return;
            }

            var artistPath = importedTracks.First().Item.Artist.Path;
            var sourceDirs = importedTracks.GroupBy(x => _diskProvider.GetParentFolder(x.Item.Path)).ToList();
            var sourcePaths = sourceDirs.Select(x => x.Key).ToList();
            var importedPaths = importedTracks.Select(x => x.Item.Path).ToHashSet(PathEqualityComparer.Instance);
            var albumDestination = GetAlbumDestination(artistPath, importedTracks);

            if (albumDestination == null)
            {
                _logger.Debug("The tracks are not in an album folder below {0}, not importing album extras", artistPath);
                return;
            }

            var extraFileImports = new Dictionary<string, AlbumExtraFileImport>();
            var trackNames = importedTracks.Select(f => Path.GetFileNameWithoutExtension(f.Item.Path)).ToList();
            var wantedExtensions = ExtraFileExtensionsList();
            var skippedDirs = new List<string>();

            // extra files in track dirs for multi-CD releases
            foreach (var sourceDir in sourceDirs)
            {
                // a disc below this dir is a source of its own
                var discsBelow = sourcePaths.Where(x => sourceDir.Key.IsParentPath(x)).ToList();
                var files = FindExtras(sourceDir.Key, trackNames, wantedExtensions).Where(x => !discsBelow.Any(d => d.IsParentPath(x))).ToList();

                if (!IsReleaseDir(sourceDir.Key, artistPath, sourcePaths, importedPaths, sourceDir.Count(), files))
                {
                    _logger.Debug("{0} holds other downloads too, not importing its extras", sourceDir.Key);
                    skippedDirs.Add(sourceDir.Key);
                    continue;
                }

                // next to the tracks that came from this dir; everything together when there is only one
                var targetDir = sourceDirs.Count == 1 ? albumDestination : GetTrackDestination(artistPath, sourceDir) ?? albumDestination;

                foreach (var file in files)
                {
                    extraFileImports.TryAdd(file, AlbumExtraFileImport.AtRelativePathFromSource(file, sourceDir.Key, targetDir));
                }
            }

            if (sourceDirs.Count > 1)
            {
                // discs of one download sit side by side in its album dir (Album/CD1, Album/CD2)
                var parentDirs = sourcePaths.Select(x => _diskProvider.GetParentFolder(x)).Distinct(PathEqualityComparer.Instance).ToList();

                // separate downloads sit side by side too, in the download client's category dir
                if (parentDirs.Count == 1 && (IsNamedReleaseDir(parentDirs.Single(), artistPath) || sourcePaths.All(x => AlbumFolderService.IsDiscFolder(Path.GetFileName(x)))))
                {
                    var parentDir = parentDirs.Single();
                    var files = FindExtras(parentDir, trackNames, wantedExtensions).Where(x => !skippedDirs.Any(d => d.IsParentPath(x))).ToList();

                    if (IsReleaseDir(parentDir, artistPath, sourcePaths, importedPaths, 0, files))
                    {
                        foreach (var file in files)
                        {
                            extraFileImports.TryAdd(file, AlbumExtraFileImport.AtRelativePathFromSource(file, parentDir, albumDestination));
                        }
                    }
                }
            }

            var firstTrack = importedTracks.First();
            var artist = firstTrack.Item.Artist;
            var albumId = firstTrack.Item.Album.Id;

            _albumExtraManager.ImportAlbumExtras(artist, albumId, extraFileImports.Values);
        }

        public void ImportTrack(LocalTrack localTrack, TrackFile trackFile, bool isReadOnly)
        {
            try
            {
                ImportExtraFiles(localTrack, trackFile, isReadOnly);
            }
            finally
            {
                CreateAfterTrackImport(localTrack.Artist, trackFile);
            }
        }

        public void ImportExtraFiles(LocalTrack localTrack, TrackFile trackFile, bool isReadOnly)
        {
            if (!_configService.ImportExtraFiles)
            {
                return;
            }

            var sourcePath = localTrack.Path;
            var sourceFolder = _diskProvider.GetParentFolder(sourcePath);
            var sourceFileName = Path.GetFileNameWithoutExtension(sourcePath);
            var files = _diskProvider.GetFiles(sourceFolder, false);
            var wantedExtensions = ExtraFileExtensionsList();

            var matchingFilenames = files.Where(f => Path.GetFileNameWithoutExtension(f).StartsWith(sourceFileName, StringComparison.InvariantCultureIgnoreCase)).ToList();
            var filteredFilenames = new List<string>();
            var hasNfo = false;

            foreach (var matchingFilename in matchingFilenames)
            {
                // Filter out duplicate NFO files
                if (matchingFilename.EndsWith(".nfo", StringComparison.InvariantCultureIgnoreCase))
                {
                    if (hasNfo)
                    {
                        continue;
                    }

                    hasNfo = true;
                }

                filteredFilenames.Add(matchingFilename);
            }

            var failed = new List<string>();

            foreach (var matchingFilename in filteredFilenames)
            {
                var matchingExtension = wantedExtensions.FirstOrDefault(e => matchingFilename.EndsWith(e));

                if (matchingExtension == null)
                {
                    continue;
                }

                try
                {
                    foreach (var extraFileManager in _extraFileManagers)
                    {
                        var extension = Path.GetExtension(matchingFilename);
                        var extraFile = extraFileManager.Import(localTrack.Artist, trackFile, matchingFilename, extension, isReadOnly);

                        if (extraFile != null)
                        {
                            break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.Warn(ex, "Failed to import extra file: {0}", matchingFilename);
                    failed.Add(Path.GetFileName(matchingFilename));
                }
            }

            if (failed.Any())
            {
                // the caller has to know: the download may be deleted after the import
                throw new IOException($"Extra files not imported: {string.Join(", ", failed)}");
            }
        }

        private void CreateAfterTrackImport(Artist artist, TrackFile trackFile)
        {
            foreach (var extraFileManager in _extraFileManagers)
            {
                extraFileManager.CreateAfterTrackImport(artist, trackFile);
            }
        }

        public void Handle(MediaCoversUpdatedEvent message)
        {
            if (message.Updated)
            {
                var artist = message.Artist ?? message.Album.Artist;

                foreach (var extraFileManager in _extraFileManagers)
                {
                    extraFileManager.CreateAfterMediaCoverUpdate(artist);
                }
            }
        }

        public void Handle(ArtistScannedEvent message)
        {
            var artist = message.Artist;

            var trackFiles = GetTrackFiles(artist.Id);

            foreach (var extraFileManager in _extraFileManagers)
            {
                extraFileManager.CreateAfterArtistScan(artist, trackFiles);
            }
        }

        public void Handle(TrackFolderCreatedEvent message)
        {
            var artist = message.Artist;
            var album = _albumService.GetAlbum(message.TrackFile.AlbumId);

            foreach (var extraFileManager in _extraFileManagers)
            {
                extraFileManager.CreateAfterTrackFolder(artist, album, message.ArtistFolder, message.AlbumFolder);
            }
        }

        public void Handle(ArtistRenamedEvent message)
        {
            var artist = message.Artist;
            var trackFiles = GetTrackFiles(artist.Id);

            foreach (var extraFileManager in _extraFileManagers)
            {
                extraFileManager.MoveFilesAfterRename(artist, trackFiles);
            }

            _ = _albumExtraManager.MoveFilesAfterRename(artist, message.RenamedFiles);
        }

        private IEnumerable<string> FindExtras(string dir, List<string> trackNames, List<string> wantedExtensions)
        {
            return FilterAlbumExtraFiles(_diskProvider.GetFiles(dir, true), trackNames, wantedExtensions);
        }

        private static IEnumerable<string> FilterAlbumExtraFiles(IEnumerable<string> files,
            IEnumerable<string> trackFileNames,
            IEnumerable<string> wantedExtensions)
        {
            return files
                .Where(x =>
                    wantedExtensions.Any(ext => x.EndsWith(ext, StringComparison.InvariantCultureIgnoreCase))
                    && !trackFileNames.Any(t => t.Equals(Path.GetFileNameWithoutExtension(x), StringComparison.OrdinalIgnoreCase)));
        }

        // True for the folder of one release: scanning it for artwork, logs and scans is safe. A track lying loose in the
        // download client's category dir, or tracks of one album taken from separate downloads, have a parent that holds
        // other downloads, or what is left of them. Scanning that one would copy every download's extras into the album.
        private bool IsReleaseDir(string dir, string artistPath, List<string> sourceDirs, HashSet<string> importedPaths, int importedFromDir, List<string> extras)
        {
            var leftBehind = _diskProvider.GetFiles(dir, true)
                .Where(x => IsAudio(x) && !importedPaths.Contains(x))
                .Select(x => _diskProvider.GetParentFolder(x))
                .ToList();

            // audio in a folder that nothing was imported from
            if (leftBehind.Any(x => !x.PathEquals(dir) && !sourceDirs.Any(s => s.PathEquals(x))))
            {
                return false;
            }

            var named = Parser.Parser.ParseAlbumTitle(Path.GetFileName(dir)) != null;

            // a few files of the release itself may be left behind (a bonus track, one that is no upgrade)
            if (!named && leftBehind.Count(x => x.PathEquals(dir)) * 2 > importedFromDir)
            {
                return false;
            }

            // A folder that isn't named like a release may be the category dir, where the folder next to the track is what
            // another download left after its import
            return IsNamedReleaseDir(dir, artistPath) || extras.All(x => IsPartOfRelease(dir, x, sourceDirs));
        }

        private static bool IsNamedReleaseDir(string dir, string artistPath)
        {
            return artistPath.IsParentPath(dir) || Parser.Parser.ParseAlbumTitle(Path.GetFileName(dir)) != null;
        }

        private bool IsPartOfRelease(string dir, string file, List<string> sourceDirs)
        {
            if (_diskProvider.GetParentFolder(file).PathEquals(dir) || sourceDirs.Any(x => !x.PathEquals(dir) && x.IsParentPath(file)))
            {
                return true;
            }

            var subfolder = SplitPath(dir.GetRelativePath(file)).First();

            return ReleaseSubfolderRegex.IsMatch(subfolder) && Parser.Parser.ParseAlbumTitle(subfolder) == null;
        }

        private static bool IsAudio(string path)
        {
            return MediaFileExtensions.Extensions.Contains(Path.GetExtension(path));
        }

        // The folder the album's extras belong in: the one its tracks have in common, below the artist folder. When an
        // import is spread over several album folders, the one that got most tracks. Never the artist folder itself.
        private string GetAlbumDestination(string artistPath, IEnumerable<ImportDecision<LocalTrack>> tracks)
        {
            var dirs = tracks.SelectMany(x => x.Item.Tracks)
                .Select(x => _diskProvider.GetParentFolder(x.TrackFile.Value.Path))
                .Where(x => artistPath.IsParentPath(x))
                .ToList();

            if (dirs.Empty())
            {
                return null;
            }

            var albumFolder = dirs.Select(x => SplitPath(artistPath.GetRelativePath(x)))
                .GroupBy(x => x[0])
                .OrderByDescending(x => x.Count())
                .First()
                .ToList();

            var common = albumFolder.Aggregate((x, y) => x.Zip(y).TakeWhile(z => z.First == z.Second).Select(z => z.First).ToArray());

            return Path.Combine(new[] { artistPath }.Concat(common).ToArray());
        }

        private string GetTrackDestination(string artistPath, IEnumerable<ImportDecision<LocalTrack>> tracks)
        {
            return tracks.SelectMany(x => x.Item.Tracks)
                .Select(x => _diskProvider.GetParentFolder(x.TrackFile.Value.Path))
                .Where(x => artistPath.IsParentPath(x))
                .GroupBy(x => x)
                .OrderByDescending(x => x.Count())
                .FirstOrDefault()?.Key;
        }

        private static string[] SplitPath(string relativePath)
        {
            return relativePath.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        }

        private List<TrackFile> GetTrackFiles(int artistId)
        {
            var trackFiles = _mediaFileService.GetFilesByArtist(artistId);
            var tracks = _trackService.GetTracksByArtist(artistId);

            foreach (var trackFile in trackFiles)
            {
                var localTrackFile = trackFile;
                trackFile.Tracks = tracks.Where(e => e.TrackFileId == localTrackFile.Id).ToList();
            }

            return trackFiles;
        }

        private List<string> ExtraFileExtensionsList()
        {
            return _configService.ExtraFileExtensions
                .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(e => e.Trim(' ', '.'))
                    .ToList();
        }
    }
}
